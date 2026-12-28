# gameshared 実装・検証報告

## UTF-16 切り出しの公開 API

公開ヘッダは `<seamless/gameshared/dotnet_text.hpp>`、名前空間は `seamless::gameshared`。

| 関数 | 用途 |
|---|---|
| `utf16_prefix(text, max_code_units)` | `text[..Math.Min(max_code_units, text.Length)]` 相当。上限が長さ以上なら文字列全体、0 なら空文字列を返す。 |
| `utf16_substring(text, start, length)` | `text.Substring(start, length)` 相当。開始位置と長さは UTF-16 符号単位で数える。範囲外は `std::out_of_range`。 |

切り出しで孤立した上位・下位サロゲートは3バイト表現で返す。対が残る場合は通常の4バイト UTF-8 になる。どちらの関数も入力全体を検査し、サロゲートの許容表現以外の不正な UTF-8 は `std::invalid_argument` で拒否する。Gateway の `ChatService.Sanitize` の長さ制限には、既存の制御文字処理と Trim の後に `utf16_prefix(text, 200)` を使う。

### LiteNetLib と JSON の実測

| 経路 | C# の結果 | C++ の扱い |
|---|---|---|
| LiteNetLib `NetDataWriter.Put(string, maxLength)` | 孤立サロゲートで `EncoderFallbackException`。対象文字列の長さヘッダと本文は書き込まれない。元の文字列に `maxLength` を指定して対の途中で切った場合も同じ。 | 切り出した文字列を NetPacket の `NetDataWriter::put` に渡す。孤立サロゲートで `false` が返り、対象文字列のバイトは追加されない。パケット全体を送らず、シリアライズ失敗として扱う。 |
| Redis Pub/Sub の `JsonSerializer.Serialize` と Progress HTTP の `JsonSerializer.SerializeToUtf8Bytes` | 孤立サロゲート1符号単位ごとに U+FFFD へ置換。既定エンコーダーでは JSON 上で `\uFFFD`。正常な対は保持され、例えば `🌿` は `\uD83C\uDF3F`。 | 切り出し結果を JSON に渡す直前に、サロゲートの3バイト表現 `` ED A0..BF 80..BF `` を1個ずつ `` EF BF BD ``（U+FFFD）へ置換する。正常な対は切り出し時に4バイトに正規化済み。JSON ライブラリの出力が UTF-8 の文字を直接書く場合も、デコード後の値は同じ。C# とバイト単位で照合する箇所はエスケープ形式も合わせる。 |

実測例として `utf16_prefix("A🌿B", 2)` は `A` と `D83C` を返す。LiteNetLib の書き込みは例外になり、Redis 用と HTTP 用のどちらの JSON も `{"Text":"A\uFFFD"}` になった。199個の ASCII 文字に `🌿` が続くチャットの200符号単位境界も同じ結果だった。Redis や HTTP の実サービスへの接続は今回の検証範囲外。

### 検証

直前に追加した .NET 文字列 API の続きとして、同じ Orca 担当が実装と検証を行った。`tests/vectors/dotnet_text.json` の `Slices` に16入力を収録した。prefix 16件、substring 13件と範囲外3件、直接上限を渡した NetPacket 書き込み16件を照合した。成功した切り出し29件では、両言語の NetPacket の成否・バイト列と、JSON のデコード値も照合した。

```powershell
./server-cpp/tools/dev.ps1 bash -c 'free -h && dotnet build server-cpp/gameshared/tests/reference/Reference.csproj --artifacts-path /build/gameshared-ref -m:2 && dotnet /build/gameshared-ref/bin/Reference/debug/Reference.dll --dotnet-text server-cpp/gameshared/tests/vectors/dotnet_text.json'
./server-cpp/tools/dev.ps1 bash -c 'free -h && cmake --build /build/gameshared -j2 && ctest --test-dir /build/gameshared -j2 --output-on-failure --timeout 45'
```

両コマンドは警告なしで終了コード0。出力の抜粋。

```text
Build succeeded.
    0 Warning(s)
    0 Error(s)

[32/32] Linking CXX executable gameshared/seamless-gameshared-test
79/79 Test #78: DotnetText.Utf16SlicingAndSerialization ................................   Passed    0.01 sec
100% tests passed, 0 tests failed out of 79
Total Test time (real) =   2.54 sec
```

## .NET 文字列の公開 API

公開ヘッダは `<seamless/gameshared/dotnet_text.hpp>`。すべて `seamless::gameshared` 名前空間にある。

| 関数 | 用途 |
|---|---|
| `fold_ordinal(std::string_view)` | OrdinalIgnoreCase の等値類を代表する文字列を返す。ASCII の代表値は既存のカタログと同じ小文字。 |
| `equals_ordinal_ignore_case(left, right)` | .NET `StringComparer.OrdinalIgnoreCase.Equals` に従って比較する。 |
| `hash_ordinal_ignore_case(text)` | OrdinalIgnoreCase の等値類ごとに同じハッシュを返す。値は C++ のプロセス内で使用する。 |
| `compare_ordinal_ignore_case(left, right)` | .NET `StringComparer.OrdinalIgnoreCase.Compare` と同じ順序で `-1`、`0`、`1` を返す。 |
| `compare_ordinal(left, right)` | .NET `string.CompareOrdinal` と同じ UTF-16 符号単位順で `-1`、`0`、`1` を返す。 |
| `is_dotnet_whitespace(char32_t)` | .NET `char.IsWhiteSpace` の文字集合で判定する。 |
| `is_null_or_whitespace(text)` | 空のビュー、または全体が空白なら true を返す。 |
| `trim(text)`、`trim_start(text)`、`trim_end(text)` | .NET と同じ文字集合で両端、先頭、末尾の空白を除いたビューを返す。 |
| `utf16_length(text)` | .NET `string.Length` と同じ UTF-16 符号単位数を返す。 |

Gateway のゾーン名照合には `equals_ordinal_ignore_case` を使える。ハッシュコンテナにはこの等値判定と `hash_ordinal_ignore_case` を組み合わせ、整列には `compare_ordinal_ignore_case(...) < 0` を使う。カタログ JSON のキーの畳み込みとカタログの列挙値の Trim は公開 API を使う。wire の空白判定も同じ文字集合を参照する。

.NET 10 Linux の実測で、U+10000 と U+E000 は Ordinal で前者が先、OrdinalIgnoreCase で後者が先になった。孤立サロゲートは単独の UTF-16 符号単位として比較し、空白には含めない。メモリ内の孤立サロゲートは3バイト表現で渡せる。対を二つの3バイト表現で渡した場合も、同じ UTF-16 列を表す通常の4バイト UTF-8 と等値になる。その他の不正バイト列は `std::invalid_argument`。比較は文字列全体を検査する。数値のハッシュは C++ の実行環境に従い、C# との比較対象は等値類と同じハッシュになる条件。Unity ランタイムでの直接実行は今回の検証範囲外。

### .NET 文字列の一致検査

ベクタは `tests/vectors/dotnet_text.json`。.NET の文字列は UTF-16 の16進列で収録する。比較は61入力の全3,721組について順序の符号と等値を照合し、等値の103組は両言語それぞれでハッシュが等しいことも検査した。トルコ語の i、ß、終止シグマ、全角英字、補助平面の大文字・小文字、孤立サロゲート、NUL を含む。Trim と UTF-16 長は66入力と null 判定1件を照合した。空白集合は U+0000～U+10FFFF を走査して得た25文字を照合し、同範囲の全1,114,112位置の畳み込みを SHA-256 で照合した。不正な UTF-8 の8件は公開 API の例外を検査した。

今回の変更、ベクタおよび検証は gameshared の範囲。Orca 指定の同一担当が継続し、共有ビルドの並列数は2以下とした。

```powershell
./server-cpp/tools/dev.ps1 bash -c 'free -h && dotnet build server-cpp/gameshared/tests/reference/Reference.csproj --artifacts-path /build/gameshared-ref -m:2 && dotnet /build/gameshared-ref/bin/Reference/debug/Reference.dll --dotnet-text server-cpp/gameshared/tests/vectors/dotnet_text.json'
./server-cpp/tools/dev.ps1 bash -c 'free -h && cmake -S server-cpp -B /build/gameshared -G Ninja "-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared" && cmake --build /build/gameshared -j2 && ctest --test-dir /build/gameshared -j2 --output-on-failure --timeout 45'
./server-cpp/tools/dev.ps1 bash -c 'free -h && cmake --build /build/gameshared -j2 && ctest --test-dir /build/gameshared -j2 --output-on-failure --timeout 45'
```

C# の生成コマンドは終了コード0。初回 C++ ビルドで出たテストコードの括弧に関する警告を修正し、再ビルドは警告なし、終了コード0。共通・NetPacket・gameshared の78件が通過した。末尾は以下のとおり。

```text
Build succeeded.
    0 Warning(s)
    0 Error(s)

[6/6] Linking CXX executable gameshared/seamless-gameshared-test
100% tests passed, 0 tests failed out of 78
Total Test time (real) =   2.72 sec
```

## Gateway / ZoneServer の共通パケット判定 API

| 公開ヘッダ | 関数・定数 |
|---|---|
| `gateway_control_validation.hpp` | `valid_gateway_control_packet` の19オーバーロード。AdmissionCommitted、ProgressEvent、NormalClose、SourceRetire、NormalRetirementApplied、SkillHandoff、GatherPermit（回復 offer / claim を含む）の生成済み NetPacket 型を受け取る。回復 offer / claim は UTC Unix ミリ秒も受け取る。 |
| `gateway_control_validation.hpp` | `acknowledgable_zone_progress_event`、`known_zone_event_terminal_outcome`、`valid_zone_event_saved_bytes_length`、`valid_zone_control_admission_purpose`。 |
| `gateway_control_validation.hpp` | `zone_control_protocol_version`、`minimum_zone_event_saved_bytes`、`maximum_zone_event_saved_bytes`、`maximum_serialized_zone_event_request_bytes`、`maximum_zone_handoff_acknowledgement_characters`、`minimum_gather_permit_frozen_request_bytes`、`maximum_gather_permit_frozen_request_bytes`、`maximum_gather_permit_lease_expiry_unix_milliseconds`。 |
| `zone_transfer.hpp` | 既存の `valid_admission_tuple` を packet の admission 検査でも使用する。`maximum_handoff_encoded_length` は手渡し wrapper の長さ検査でも使用する。 |

## 今回追加した公開 API

| ヘッダ | 型・関数 |
|---|---|
| `lifecycle_authority.hpp` | `ZoneLifecycleAuthorityRecord` と `ZoneLifecycleFullC2`（既存 admission tuple の別名）、`ZoneLifecyclePlacementIdentity`、`ZoneLifecycleOriginalLease`、`ZoneLifecycleOutboxSnapshot`、`ZoneLifecycleCorrelations`、`ZoneLifecycleRetirementReceipt`、`ZoneLifecycleGatherPermit`、`ZoneLifecycleSignedHandoff`。 |
| `lifecycle_authority.hpp` | `ZoneLifecycleAuthorityRole`、`ZoneLifecycleAuthorityPhase`、`ZoneLifecyclePermitPhase`、`ZoneLifecycleOperationIntent`、`ZoneLifecycleRecoveryAction`、`ZoneLifecycleOutboxSealState`、`ZoneLifecycleLeaseMode`、`ZoneLifecycleReceiptReason` は正本の数値に対応。 |
| `lifecycle_authority.hpp` | `ZoneLifecycleAuthorityCodec::encode` / `decode` / `validate_record` は権限レコードを検証し、canonical bytes・復号済み値・`ZoneLifecycleAuthorityError` を返す。`maximum_encoded_authority_record_bytes` は 14,369。 |
| `lifecycle_authority.hpp` | `ZoneLifecycleAuthorityValidator::validate_record` / `is_legal_descendant` は単体検証と前後レコードの遷移判定。`ZoneLifecycleGatherPermit::is_strictly_subsequent_to` は command epoch と sequence を比較する。 |
| `lifecycle_authority.hpp` | `lifecycle_placement_identity` は C2 から placement identity を取り出す。`encode_identity` はレコード用、`encode_storage_identity` は永続ファイル名用の identity を符号化する。`ZoneLifecycleSignedHandoff::payload` / `payload_hash` は埋め込み payload とその SHA-256 を返す。 |
| `zone_transfer.hpp` | `ZoneTransferSkillHandoffImportLedger` のコンストラクタ、`count`、`try_import`、`try_get_for_activation`、`try_abort`、`try_release_retired_destination`。返却型 `Activation` は cooldown の写しと初回 import の単調時計時刻。 |

変更先は `server-cpp/gameshared/` と、`server-cpp/CMakeLists.txt` の `netpacket` と `auth` 間に追加した `gameshared` の1行。サービス側、C#、Unity の既存ファイルは編集していない。C++ 側のターゲットは `seamless_gameshared`、名前空間は `seamless::gameshared`。C++ テストは収録済み JSON を読み、.NET SDK を要求しない。

## 公開 API

すべてのヘッダは `include/seamless/gameshared/` 配下にある。

| ヘッダ | API と用途 |
|---|---|
| `lifecycle_recovery.hpp` | `maximum_lifecycle_serialized_bytes` は15種のパケット長上限を算出し、`validate_lifecycle_recovery` は生成済み netpacket 型の内容と任意の実受信長を検証する。 |
| `lifecycle_recovery.hpp` | `lifecycle_recovery_request_bytes` / `lifecycle_recovery_request_digest` は5種の要求の正規化と SHA-256 を返す。 |
| `lifecycle_recovery.hpp` | `lifecycle_original_authority_hash` / `lifecycle_original_authority_key` / `valid_lifecycle_original_key` は回復元 admission のハッシュ、キー生成、書式検査を提供する。 |
| `lifecycle_recovery.hpp` | `canonical_recovery_base64` は復号上限と正規形式を検査する。HTTP の上限は `lifecycle_http_max_request_bytes` / `lifecycle_http_max_response_bytes`。 |
| `zone_transfer.hpp` | `valid_admission_tuple` / `validate_handoff` は admission と引き継ぎ内容を検査し、`TransferSkillCatalogSnapshot` は cooldown 上限の参照用スナップショットを作る。 |
| `zone_transfer.hpp` | `handoff_bytes` / `encode_handoff_base64` / `decode_handoff_base64` / `handoff_hash` は引き継ぎの正規化、符号化、復号、ハッシュを提供する。 |
| `zone_transfer.hpp` | `decode_handoff_secret` / `valid_remote_handoff_secret` は鍵の書式と既存鍵との同一性を検査し、`sign_handoff` / `verify_handoff` は引き継ぎ MAC を計算・照合する。 |
| `zone_transfer.hpp` | `valid_orchestration_identity` / `orchestration_bytes` / `sign_orchestration` / `verify_orchestration` は8種類の identity、正規入力、MAC を扱う。 |
| `zone_progress_event.hpp` | `encode_zone_progress_event` は保存形式を生成し、`decode_zone_progress_event` は Gateway / Progress の受理条件、`decode_zone_progress_event_for_zone` は Zone の受理条件と例外種別を適用する。 |
| `canonical.hpp` | `normal_progress_command_bytes` / `normal_progress_command_hash` と placement switch の bytes / hash API はドメイン付き big-endian の正規化と SHA-256 を提供する。 |
| `zone_geometry.hpp` | `ZoneCoordinateFrame::create` / `translate_to` / 等価比較は double の原点と float のローカル座標を扱う。 |
| `bounded_event_channel_policy.hpp` | `BoundedEventChannelPolicy` はチャネル3のピア認証状態、受信可否、フラグメントとリオーダーウィンドウの予約、期限、測定値を管理する。 |
| `zone_geometry.hpp` | `event_channel_capacity` と `valid_event_fragment_begin` / `retain` / `completion` はチャネル3の容量とフラグメントを判定する。 |
| `contracts.hpp` | Progression / Trade / Friend / Lifecycle Recovery / Admin の値型と定数、`CombatFaction`、Admin の ID・payload・world document の検証を提供する。 |
| `catalogs.hpp` | `parse_*` / `load_*` は item・quest・skill・reward を読み、結果型に値とエラー種別を返す。各カタログの `find` 系関数で定義を引く。 |
| `catalogs.hpp` | `ItemCatalog::fingerprint` / `progress_catalog_bundle_fingerprint` は定義の指紋を返し、`valid_inventory_stack` / `valid_equipment_item` / `valid_discovered_item` はキャラクター状態を検証する。 |
| `catalogs.hpp` | `catalog_environment_variable` / `catalog_path` はサービス別環境変数と同梱データの配置先を解決する。 |
| `starter_town.hpp` | ゾーン・採集点・サービス点の定数と検索、座標からの所有ゾーン判定、機能フラグ、指紋を提供する。 |

## C# ベクタとの照合

| 形式 | ベクタ・データ件数 |
|---|---:|
| Lifecycle Recovery | 長さ上限90、全15パケットの検証・digest 48、Bootstrap 境界20、回復元キー4、HTTP上下限2 |
| Zone Transfer | handoff 7、復号16、引き継ぎスキルカタログ10、orchestration 本体8、追加の検証4 |
| Zone Progress Event | 符号化12、復号144 |
| Progress command / placement switch | 各7。既存 Progress の command hash も同じ7で比較 |
| Bounded Event Channel | 容量8、開始12、保持8、完了5 |
| ZoneCoordinateFrame | 6 |
| 共有契約 | Admin 13、Admin world document 12、Admin operation 16、CombatFaction 3、通信版定数6 |
| カタログ | 検証入力46、実データで item 18・recipe 6・starting item 1・quest 6・skill 10・reward 7、item と bundle の指紋各1 |
| StarterTown | コード内定義は zone 4・採集点15・サービス点5、ゾーン境界30、機能フラグ8、指紋1 |

C# コンソールは正本のソースを `Compile Include` でリンクする。Zone 側の未使用ファクトリをコンパイルするため、最小限の `ZoneOutboxIdentity` 型をテスト側に置いた。通常コマンドと配置切替は C# が公開するハッシュにバイト列が一致することを生成時に検証する。Lifecycle Recovery の正規化は C# が公開する digest を照合した。既存テストから回復パケット、再送、ハンドオフ、境界・親子関係、カタログなどのケースを移植した。

保存イベントは全切断位置、宣言過大、不正 UTF-8、整数・GUID・種別の不正を照合する。Gateway / Progress は失敗で返し、Zone は `invalid_data` / `end_of_stream` / `invalid_argument` のいずれかで返す。空の GUID に対する両実装の扱いの差もベクタに収録した。

## 適用範囲と呼び出し側

- Gateway は設定値が未指定なら実行ファイルのカタログ同梱ディレクトリを渡す。ロード結果の catalog_startup_action で、空カタログへのフォールバックと起動拒否を分ける。該当機能の無効化とログは Gateway 側で行う。
- Progress は `load_items(path, true)` で厳密なメタデータを要求する。通常コマンドの既存本体には未編集で、テストの独立ターゲットに比較用として取り込んだ。Progress 側の置き換えと RPC の JSON プロパティ投影は Progress 担当。
- Zone で保存イベントを読む場合は decode_zone_progress_event_for_zone を選ぶ。チャネル3の共有ポリシーには、Gateway が ZoneProgressEventRequest2Packet、Zone が受信対象の Terminal2 の NetPacket hash を渡す。各サービスは接続世代と activate / purge の呼び出し順を管理する。
- 複数サービスから使う保存イベントの Zone 側デコーダ、引き継ぎスキルカタログ、オリジナル回復キー、Admin world の検証を同梱した。配送キュー、回復の状態遷移、クエスト進行、所持品の更新、消費者やソケットの管理は各サービスの責務とした。

## 適用範囲

- Gateway と Progress の起動分岐はカタログ API と C# 正本のコードから確認した。実サービスの起動、DB、Unity Editor、Gateway / Zone の C++ adapter はこのモジュールの検証対象外。
- C++ の共有 DTO は値と検証を提供する。HTTP の JSON シリアル化とサービス固有の例外ラッピングは各サービスの担当。
- カタログの診断文はリンクした .NET 10 のコンテナで比較した。OS 由来の読み込み失敗の診断文は環境によって変わりうる。

## 初回実装時の開発用コンテナ実行証拠

以下は PowerShell から実行した。3コマンドは終了コード0。最後の実行では gameshared 18件、依存モジュール25件が通り、ビルド出力に警告はなかった。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/gameshared -G Ninja '-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared'
./server-cpp/tools/dev.ps1 bash -c 'dotnet build server-cpp/gameshared/tests/reference/Reference.csproj --artifacts-path /build/gameshared-ref && dotnet /build/gameshared-ref/bin/Reference/debug/Reference.dll server-cpp/gameshared/tests/vectors/reference.json'
./server-cpp/tools/dev.ps1 bash -c 'cmake --build /build/gameshared -j 2 && ctest --test-dir /build/gameshared --output-on-failure --timeout 45'
```

```text
-- Generating done
-- Build files have been written to: /build/gameshared

Build succeeded.
    0 Warning(s)
    0 Error(s)
Time Elapsed 00:00:05.56

[13/16] Linking CXX static library gameshared/libseamless_gameshared.a
[16/16] Linking CXX executable gameshared/seamless-gameshared-test
43/43 Test #43: GamesharedReference.StarterTown ... Passed    0.04 sec
100% tests passed, 0 tests failed out of 43
Total Test time (real) =   1.26 sec
```

## 再検証の内容

同じ担当が前回差分を修正した。ディスパッチの作業範囲が既存実装の続きで、追加の担当起動は指示されていないため、既存ベクタとソースを維持して自分で続けた。

### カタログ

`CatalogResult` の `error`、`exception_type`、`message` と `catalog_startup_action` を実装した。Gateway の `TryParse` が通常の失敗を返す場合は、空カタログを設定して機能を止める。item の配列内の null など、C# で例外が外へ伝播する場合は起動拒否にする。Progress ではカタログの読込失敗が起動拒否になる。quest / skill の失敗に付けるサービス固有の接頭辞は Progress 側の扱い。

JSON の型変換は入力順に行い、その後にカタログを検証する。items の版番号は item / starting item / recipe の後、quest の前提 ID 未定義判定は循環判定より前、skill の全行の基本制約検査は効果検査より前。Progress item は厳密 JSON、重複、永続化メタデータ、Gateway item への投影、定義の列挙値、開始アイテム上限の順。未知プロパティの重複も .NET の OrdinalIgnoreCase で検出する。実測した JSON 位置は UTF-8 の行内バイト位置で照合した。

### 孤立サロゲートと入口

| 入口・形式 | C# 実測結果と C++ の対応 |
|---|---|
| プロセス内の通常 Progress command | `Encoding.UTF8` が孤立コード単位1つにつき U+FFFD に置換する。C++ は等価な3バイト列または置換済みの入力で同じハッシュになる。null は空文字を渡す。 |
| Placement switch、Lifecycle Recovery の wire 検証と原本キー、Transfer handoff と orchestration、Zone event | 厳密 UTF-8、または先行する検証で拒否する。C# の API ごとの false / 例外を参照ベクタに記録し、C++ は対応する失敗値を返す。ハッシュに文字列を含まない座標変換、チャネル容量・ポリシー、列挙と StarterTown の固定データには対象の文字列入力がない。 |
| プロセス内の Admin | CatalogKey と RequestId は UTF-16 コード単位数で判断し、Payload は置換後の UTF-8 バイト長を使う。該当の孤立コード単位は許容する。Identifier は ASCII のため拒否する。 |
| UDP の NetPacket 文字列と保存イベントの文字列 | サロゲートのコードポイントを直接表す不正 UTF-8 はデコーダが拒否する。正しい UTF-8 は孤立サロゲートを表現できないので、文字列 DTO に到達するのは妥当な文字列か、入力に元から U+FFFD がある場合。 |
| Gateway / Progress item の `File.ReadAllText` | UTF-8 の不正バイト列は StreamReader が置換する。UTF-16 BOM 付きファイルの孤立コード単位も文字列の読み込み時に置換する。UTF-8、UTF-16 LE/BE、UTF-32 LE/BE の BOM を入力に含めた。 |
| Progress Reward のストリーム | UTF-8 BOM を読み飛ばし、既知の文字列値に含まれる不正 UTF-8 は JSON 例外。未知の値は読み飛ばせる。UTF-16 BOM のストリームは JSON として拒否する。 |
| JSON の ASCII エスケープ | `\uD800` はファイル経由で届きうる。Gateway は既知文字列を読む場合に JSON エラーにし、未知の値は読み飛ばせる。プロパティ名は DTO 読込や Progress の重複検査で検査される。 |

### チャネル3

`bounded_event_channel_policy.hpp` が C# の具象ポリシーに対応する。C++ は lnl 非依存で、呼び出しの対応表・ロック・接続世代・トークン寿命は [README](README.md) に記載した。C# の Gateway テストを基にした操作列は、準備、認証後の窓予約、公開、ReliableOrdered の受信、上限、失効後の release と purge、交代を含む。C# の実際の LiteNetLib loopback で activate / purge の予約量も確認し、C++ 状態機械の結果と比較する。Unity の容量オーバーフローは既存の純粋容量ベクタで比較する。Unity の設定値を読むコンポーネントと Gateway / Zone の adapter は各サービスの範囲。



## 再検証の件数と実行証拠

| 追加または照合を強化した形式 | C# ベクタ件数 |
|---|---:|
| カタログ診断と起動分岐 | 追加54件。Gateway Item 28、Progress Item 12、Quest 3、Skill 5、Reward 6。既存46件も診断文まで比較 |
| カタログファイルのエンコーディング | Item 9、Reward 6 |
| Progress の bundle 指紋 | 非ASCII識別子の並び順と小数の2件 |
| 孤立サロゲートと文字列の境界 | 5入力を Lifecycle、Transfer、Zone event、Progress command、placement、Admin に適用。通常コマンドの null 1件、NetPacket と保存イベントの生バイトで各1件 |
| チャネル3の状態と予約量 | 状態機械の36操作、C# LiteNetLib の activate / purge 操作列1件 |

全ベクタが一致した。C# のチャネル3 API が公開するのは受理の真偽・予約オブジェクトとカウンターであり、拒否理由の列は各ケースの前提から設定し、C++ の理由と照合した。C# loopback では activate が 69,632 バイトを予約し、invalidate 後の purge で 0 に戻った。

PowerShell で次を実行した。いずれも終了コード0。C++ は gameshared 24件と依存モジュール45件が通過し、再ビルドの出力に警告はなかった。

```powershell
./server-cpp/tools/dev.ps1 bash -c 'dotnet build server-cpp/gameshared/tests/reference/Reference.csproj --artifacts-path /build/gameshared-ref && dotnet /build/gameshared-ref/bin/Reference/debug/Reference.dll server-cpp/gameshared/tests/vectors/reference.json'
./server-cpp/tools/dev.ps1 bash -c 'cmake -S server-cpp -B /build/gameshared -G Ninja "-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared" && cmake --build /build/gameshared -j 4 && ctest --test-dir /build/gameshared --output-on-failure --timeout 45'
```

```text
Build succeeded.
    0 Warning(s)
    0 Error(s)
Time Elapsed 00:00:38.43

[18/20] Linking CXX static library gameshared/libseamless_gameshared.a
[20/20] Linking CXX executable gameshared/seamless-gameshared-test
69/69 Test #69: GamesharedReference.StarterTown ... Passed    0.15 sec
100% tests passed, 0 tests failed out of 69
Total Test time (real) =   9.89 sec
```

.NET の OrdinalIgnoreCase 表を再生成する場合は、上のビルド後に次を実行する。

```powershell
./server-cpp/tools/dev.ps1 dotnet /build/gameshared-ref/bin/Reference/debug/Reference.dll --ordinal-case-table server-cpp/gameshared/src/ordinal_case_ranges.inc
```

## Import ledger・権限レコードの対応

同じ gameshared の作業を継続し、ディスパッチの指定に従って実装とローカル検証を担当した。

### 公開メンバーの照合

| C# 正本 | C++ の対応／個別に公開しない理由 |
|---|---|
| `ZoneTransferSkillHandoffProtocol.cs` の `ITransferSkillCatalog` の全プロパティ・lookup、`TransferSkillCatalogEntry`、`TransferSkillCatalogSnapshot` | `TransferSkillCatalogSnapshot::create`、`entries`、`maximum_entries`、`maximum_id_bytes`、`maximum_cooldown` と値型の定義。C++ は検証済みのスナップショットを受け取るため抽象インターフェースを公開しない。 |
| `ZoneTransferAdmissionTuple`、`ZoneTransferSkillCooldown` の constructor、properties、`Copy`、`Equals`、`GetHashCode` | 同名の値型とフィールド。コピーは値のコピー、tuple の等価は `operator==`。cooldown 専用の Equals と .NET のオブジェクトハッシュを公開していない。 |
| `ZoneTransferSkillHandoffPayload` の constructor、properties、`Copy`、`IsValid` 2種、`CanonicalBytes`、`PayloadHash`、`EncodeBase64`、`TryDecodeBase64` | `ZoneTransferHandoff` と値コピー、`validate_handoff` 2種、`handoff_bytes`、`handoff_hash`、`encode_handoff_base64`、`decode_handoff_base64`。最大値は公開定数、`Domain` / `Version` はコーデックの内部定数。 |
| `ZoneTransferSkillHandoffPayload.ValidTuple / ValidPurpose / CanonicalGuid / CanonicalZoneManagerId` | `valid_admission_tuple` は公開。目的と GUID の部分判定は内部に保持。 |
| `ZoneTransferHandoffSecret.TryDecode / IsValidForRemoteV2 / Sign / Verify` | `decode_handoff_secret / valid_remote_handoff_secret / sign_handoff / verify_handoff`。 |
| `ZoneTransferSkillHandoffImportLedger` の constructor、`Count / TryImport / TryGetForActivation / TryAbort / TryReleaseRetiredDestination` | 今回追加した同名の型と対応する snake_case のメソッド。ACK と取得結果は optional、activation は所有する値の写し。処理は単一の所有者が直列化する。 |
| `ZoneTransferOrchestrationProtocol.cs` の基底 packet と8種の具象 packet の全プロパティ | `netpacket/generated/packets.hpp` の8種に平坦化。MAC の正規化対象を `OrchestrationRequest` に投影し、motion/input/catch-up などの通信フィールドは NetPacket 型で保持。継承階層の重複は設けていない。 |
| `ZoneTransferOrchestrationIdentity` の constructor、properties、`Copy / Equals / GetHashCode` | `ZoneTransferIdentity` と `OrchestrationRequest::handoff_payload_hash` に分かれる。値コピーで保持し、専用 Equals・GetHashCode は公開していない。 |
| `ZoneTransferOrchestrationCanonical.IsValidIdentity / CanonicalBytes / Sign / Verify`、定数群 | `valid_orchestration_identity / orchestration_bytes / sign_orchestration / verify_orchestration`。8種の `OrchestrationKind` が direction と kind を内部で決める。任意 direction / kind を渡す汎用 API は公開していない。 |
| `Populate / CopyIdentity / TryReadIdentity / TryReadTuple / TryReadDrainBeginEvidence / LowerSha256 / CanonicalGuid` | 型をまたぐ投影と個々の書式は独立した公開 API を持たない。`TryReadDrainBeginEvidence` の検証は `verify_orchestration` の drain begin 分岐に含まれ、decoded handoff の取得には `decode_handoff_base64` を使う。 |
| `LifecycleRecoveryWireProtocol.cs` の2種の enum と11種の抽象 packet body | `LifecycleRecoveryKind / LifecycleRecoveryOwnerBindingKind`。全 body のフィールドを15種の生成済み netpacket 具象型に平坦化して使用。 |
| `LifecycleRecoveryWireShape.TryValidate / TryValidateSerialized / CanonicalBase64 / MaximumSerializedBytes / IsWithinSerializedLimit / MaximumAuthorityBase64Characters` | `validate_lifecycle_recovery` は第3引数があれば正確な受信長も照合。`canonical_recovery_base64 / maximum_lifecycle_serialized_bytes` は公開。単独の Base64 文字数と長さ範囲判定は内部計算に保持。 |
| `LifecycleRecoveryWireShape` のプロトコル版・バイト上限・分類・判定文字列と `LifecycleRecoveryWireRequestDigest.TryCompute` | `lifecycle_control_queue_limit` を公開し、ほかのサイズ・文字列定数は wire 実装と生成型の既定値に保持。`lifecycle_recovery_request_digest` は5種の要求に対応し、`lifecycle_recovery_request_bytes` も公開。 |

### 権限レコードの利用箇所と移植範囲

正本は Unity の `Assets/_Server/Scripts/Progress/ZoneLifecycleAuthorityRecord.cs`。backend は `ProgressDomain.csproj` の Link で取り込む。C++ は既存の `ZoneTransferAdmissionTuple` を FullC2 に再利用する。

| C# の型・機能 | ZoneServer | Gateway | Progress | gameshared |
|---|---|---|---|---|
| Record、FullC2、placement identity、original lease、outbox snapshot | runtime、sidecar の保存と復元 | recovery authority・claim の照合 | claim と checkpoint のフィールド照合 | 値型、C2 からの identity 投影、単体検証を公開 |
| phase / role / permit / action / intent / seal / lease 列挙、correlations・receipt・permit・signed handoff | 遷移、排他、永続化 | recovery evidence と request の照合 | checkpoint・permit・完了証拠の照合 | 正本の数値、permit 上限 1 / 32,768、handoff 上限 12,288、各値型を公開。C# の参照型コピーや enum ToString は個別 API にしていない |
| Codec と最大長・identity 符号化 | sidecar レコード・ファイル識別 | BootstrapCoordinator の wire 上限、VerifiedAuthorityFactory / ProgressClient の canonical 照合 | ClaimService.TryRecord の decode → encode バイト照合 | codec、上限 14,369、2種の identity encode を公開。固定の書式版と text 上限は内部 |
| Validator.ValidateRecord / IsLegalDescendant | runtime と sidecar 書き込み・前後スロット検査 | VerifiedAuthorityFactory と BootstrapCoordinator で過去レコードを検査 | ClaimService の checkpoint / takeover | 両メンバーを公開。同世代、降順、世代だけの変更は拒否。状態の遷移が合法なら世代差は1に限定しない |
| CheckpointProof、スロット、exact bytes と SHA-256 の照合 | Sidecar の入出力・proof 構築 | VerifiedAuthorityFactory の前後 bytes/hash と接続・claim の照合 | DB 既存 checkpoint と照合 | codec と遷移だけを共有。proof の保存・認証・所有権は各サービスの境界 |
| HandoffCanonical、AuthorityValue、OriginalAuthorityKey | ネストした handoff 検証、回復 locator | 回復元の確認 | claim の回復元照合 | handoff の復号は既存共有コーデックを使用。raw handoff の書式と SHA-256 は signed handoff 型で参照。原本キー API は既存 `lifecycle_recovery.hpp`。UTF-8、GUID、hash の内部ユーティリティは個別に公開しない |

### 利用側の接続

Zone の `authority_sidecar_record.cpp` の `encode_authority` → `ZoneLifecycleAuthorityCodec::encode`、`decode_authority` → `ZoneLifecycleAuthorityCodec::decode`、`legal_descendant` → `ZoneLifecycleAuthorityValidator::is_legal_descendant`。旧 `AuthorityRecord` の receipt / permit / handoff は生バイトから型付き optional へ、5要素の相関配列は `ZoneLifecycleCorrelations` へ、`c2` は `original_c2` へ対応する。Zone の外部 `OutboxIdentity` への一致検証は sidecar 側に置き、共有 codec が検査するレコード内の C2・lease・outbox の一致とは別に行う。proof に使う元 bytes と digest も sidecar 側で保持する。

静的比較で、Zone の旧実装は全失敗を同じ `invalid_argument` に変換し、先頭の generation や role を直ちに検査する。正本は version を確認してから各部を読み、余剰を棄却した後で generation と role の意味を検査する。たとえば role と session の UTF-8 がともに不正な入力では、C# は最初に UTF-8 で失敗した。共有 codec のエラー分類はこの順に合わせ、正本が `false` を返した場合に任意の診断 enum を添える。既存 Zone codec は外部 `OutboxIdentity` を引数に取るため、同じバイト列でも外部 identity が違えば拒否する。正本 codec の同じ入力は単体で復号し、呼び出し側の照合で拒否する。

Gateway / Progress では canonical Base64 などの wire 検査に共有 codec の最大長を渡せる。受信した権限レコードは `decode` して `encode` したバイト列と照合し、必要に応じて元 bytes の SHA-256 と generation を既存 proof と照合する。codec の埋め込み handoff 検査は構造と hash の照合までで、鍵付き MAC の検証は転送プロトコル側で行う。

ImportCoordinator は `try_import` に認証済み Gateway と現在の Prepared destination を渡す。ACK は同一 `handoff_id + payload_hash` で再生される。初回時刻と cooldown は維持され、初回より前の activation だけが時刻条件で失敗する。自動期限や eviction は C# に存在せず、上限に達したまま保持する。Abort は handoff ID・hash・完全な destination が必要。退役時の解放は完全一致した候補がちょうど1件の場合だけ成功する。

### 参照ベクタ

| 対象 | C# で生成した件数と内容 |
|---|---|
| Import ledger | 上限1と2の操作列で計60操作、コンストラクタ境界1件。Gateway の `ImportLedger_IsBoundedExactAndKeepsFirstImportTimeAndFrozenPayload` と同一 destination の並行 handoff の取消、Unity Direct の定員を超える再訪、および UDP テストの飽和時の再送・退役の要点を純粋台帳の操作へ移した。 |
| Authority codec | 正常31件、不正28件、2レコードの全切断位置1,991件。D/N の zone ID、GUID の .NET バイト順、厳密 UTF-8、上限、全フェーズと optional、末尾余剰、複数の不正がある場合の先行エラーを比較。 |
| Authority validator | 966組。合法39組、不成立927組。世代差、exact C2 と lease、outbox の増減、permit の再発行と回復、handoff 受領・送出、receipt と終端を含む。 |
| Checkpoint proof | C# の Sidecar を Link して `ZoneLifecycleAuthorityCheckpointProof` の11件を採取。合法3件、不成立8件。C++ テストは公開 codec・validator と SHA-256 を組み合わせ、欠落・余分な前世代、世代の同値、別レコードの bytes、改変 hash を比較。 |

参照生成の実行コマンド

```powershell
./server-cpp/tools/dev.ps1 bash -c 'dotnet build server-cpp/gameshared/tests/reference/Reference.csproj --artifacts-path /build/gameshared-ref && dotnet /build/gameshared-ref/bin/Reference/debug/Reference.dll server-cpp/gameshared/tests/vectors/reference.json'
```

```text
Build succeeded.
    0 Warning(s)
    0 Error(s)
Time Elapsed 00:00:27.50
```

C++ の構成・再ビルド・テストの実行コマンド

```powershell
./server-cpp/tools/dev.ps1 bash -c 'cmake -S server-cpp -B /build/gameshared -G Ninja "-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared"'
./server-cpp/tools/dev.ps1 bash -c 'cmake --build /build/gameshared -j 4'
./server-cpp/tools/dev.ps1 ctest --test-dir /build/gameshared --output-on-failure --timeout 45
```

```text
[4/5] Building CXX object gameshared/CMakeFiles/seamless-gameshared-test.dir/tests/reference_test.cpp.o
[5/5] Linking CXX executable gameshared/seamless-gameshared-test
60/73 Test #60: GamesharedReference.TransferSkillHandoffImportLedger ... Passed    0.14 sec
61/73 Test #61: GamesharedReference.LifecycleAuthorityCodec ... Passed    0.23 sec
62/73 Test #62: GamesharedReference.LifecycleAuthorityRejectsMalformedAndTruncated ... Passed    0.28 sec
63/73 Test #63: GamesharedReference.LifecycleAuthorityLegalDescendants ... Passed    0.26 sec
100% tests passed, 0 tests failed out of 73
Total Test time (real) =  11.43 sec
```

終了コードはすべて0。最終ビルドの警告は0件。C++ の共通モジュールと参照ベクタを確認した。サービス側の置換と実際のソケット・DB・sidecar 書き込みを含む統合は利用側の範囲。

## Gateway / ZoneServer パケット判定の照合

担当中の gameshared を同じディスパッチで継続し、参照生成と C++ を自分で検証した。

### 二重定義の調査と対応

Gateway は `backend/gateway/GatewayServer/GatewayControlPackets.cs`、ZoneServer は `unity/Assets/_Server/Scripts/Packets/GatewayControlPackets.cs`。以下の行番号は各ファイルのクラス冒頭。両者の公開メソッドと内部の条件式、`_Shared/Scripts/Packets/` と `_Shared/Scripts/Networking/` の C# ファイルも照合した。

| C# の場所・関数 | Gateway の使用例 | ZoneServer の使用例 | gameshared での対応 |
|---|---|---|---|
| Gateway 615 / Unity 385 `ZoneNormalClosePacketValidation.IsValid`（Begin / Ready） | `GatewayNormalReplacementWireAdapter` | `ZoneNormalCloseCoordinator` | 2 overload。admission、retirement ID、Ready の final sequence |
| Gateway 679 / Unity 453 `ZoneSourceRetirePacketValidation.IsValid`（Retire / Receipt / Confirm / NormalApplied / NormalAppliedReceipt） | `GatewayNormalReplacementCoordinator`、`GatewayTransferOrchestrationHostBinding` | `ZoneSourceRetirementCoordinator`、`ZoneTransferDrainCoordinator` | 5 overload。退役理由、各 ID、final sequence。NormalApplied 系だけ Close 限定 |
| Gateway 716 / Unity 490 `ZoneEventTransportPacketValidation.IsValid`（Committed / Receipt / ProgressEvent Request / Terminal）、`IsAcknowledgable`、`HasValidSavedBytesLength`、`IsKnownTerminalOutcome`、`HasValidAdmissionTuple`、`HasValidAdmissionPurpose`、4定数 | `RemoteZonePlacementAdmissionBridge`、`GatewayZoneEventRuntime` | `ZoneOutboxAdmissionCoordinator`、`GatewayZoneEventTransportAdapter`、`ZoneOutboxEventSender` | 4 overload と4補助関数、4定数。tuple は既存 `valid_admission_tuple` へ接続。private の Text / CanonicalD / CanonicalN / CanonicalZoneManagerId / LowerSha256 は既存内部の UTF-8 / GUID / hex 判定を使用。SerializedLength は NetPacket hash とフィールド長を数える内部処理 |
| Gateway 776 / Unity 550 `ZoneTransferSkillHandoffPacketValidation.IsValid`（Handoff / Ack） | `GatewayTransferOrchestrationHostBinding` | `GatewayConnector`、`ZoneTransferSkillHandoffImportCoordinator` | 2 overload。ここでは envelope だけ検査し、payload の復号・MAC 検証は既存 `zone_transfer.hpp` 側。文字数は C# の UTF-16 単位 |
| Gateway 786 / Unity 560 `ZoneGatherPermitPacketValidation.IsValid`（Request / Grant / Release / ReleaseReceipt）、frozen request の上下限、内部 UpperSha256 | `GatewayGatherPermitCoordinator` | `GatewayConnector`、`ZoneGatherPermitRegistry`、`ZoneLifecycleAuthorityAdapters` | 4 overload、上下限定数、内部の大文字 SHA-256 判定。Request だけ NodeId と transfer generation を追加検査 |
| Gateway 800 / Unity 575 `ZoneGatherPermitRecoveryPacketValidation.IsValid`（RecoveryOffer / RecoveryClaim）、内部 GatewayText、GUID・有効期限の制約 | `GatewayGatherPermitRecoveryCoordinator` | `ZoneGatherPermitRegistry` | 2 overload。有効期限判定の現在時刻は UTC Unix ミリ秒で呼出側から受け取る |
| Shared Networking の `LifecycleRecoveryWireProtocol.cs`。WireShape の `TryValidate / TryValidateSerialized / IsWithinSerializedLimit / MaximumSerializedBytes / MaximumAuthorityBase64Characters / CanonicalBase64` と定数、`TryCompute` | Gateway のプロジェクトが Link | Unity が同ソースを使用 | 既存 `lifecycle_recovery.hpp`。長さ計算の一部は内部。詳細は前節の公開メンバー表 |
| Shared Networking の `ZoneTransferOrchestrationProtocol.cs`。8種の `Verify`、`TryReadIdentity / TryReadTuple / IsValidIdentity / TryReadDrainBeginEvidence / LowerSha256 / CanonicalGuid` と版・kind・direction 定数 | ProgressDomain の Link を介して Gateway の転送処理が使用 | Unity の転送処理 | 既存 `zone_transfer.hpp`。生成済み packet からの各フィールドの投影・コピーは通信側。詳細は前節の公開メンバー表 |
| Shared Networking の `ZoneTransferSkillHandoffProtocol.cs`。`IsValid`、`ValidTuple / ValidPurpose / CanonicalGuid / CanonicalZoneManagerId`、secret の `TryDecode / IsValidForRemoteV2 / Verify`、import ledger と上限 | ProgressDomain の Link を介して Gateway の転送処理が使用 | Unity の転送処理 | 既存 `zone_transfer.hpp`。payload・secret・状態を扱う。新しい envelope 判定に引き受けさせる範囲は wrapper のみ |
| Shared Networking の `BoundedEventChannelPolicy.cs`。容量・fragment の上限、Prepare / Publish / CanReceive / IsCurrent、Begin / Retain / Allocate / IsExpired と予約処理 | Gateway のプロジェクトが Link | Unity が同ソースを使用 | 既存 `zone_geometry.hpp` と `bounded_event_channel_policy.hpp`。チャネル状態機械であり新しい packet 判定に含めない |
| Shared Networking の `ZoneCoordinateFrame.cs`。版、`TryCreate / TryTranslateTo / Equals` | Gateway のプロジェクトが Link | Unity が同ソースを使用 | 既存 `zone_geometry.hpp`。座標の値・演算の検証 |
| Shared Packets の AdminWorldSceneBinding、Combat、Entity、Movement、StarterTownService、Trade、ZoneTransfer | 共用型と Gateway にある対応 packet 型 | 共用型 | 調査対象にパケットの判定メソッドなし。DTO の bool フィールドや既定値は生成済み NetPacket の範囲 |

Gateway は `is not null` や C# の pattern matching、Unity は `!= null` や連結した比較式を使う箇所がある。モード、終端 outcome、GUID、SHA-256 と長さの条件を比較し、判定の差は見つからなかった。

両 C# の private な退役検査は receipt が null のとき GUID 検査を省略するため、インメモリで null を入れた Receipt は有効になる。NetDataWriter は null を長さ0で書き、NetDataReader は空文字に復号する。生成済み C++ packet の空文字は双方の C# の空文字と同様に拒否する。C# 側の null-only ケースも参照コンソールで別途照合した。

### 呼び出し側への引き継ぎ

`server-cpp/gateway/src/recovery_event.cpp` の private `valid_terminal(packet)` は `valid_gateway_control_packet(packet)` に直接対応する。チャネル・キュー・ピアの確認は送信側に残る。送信側の `send_zone_event` から `acknowledgable_zone_progress_event` を呼ぶと `Recorded=false` の有効な terminal まで送れなくなる。ACK eligibility が必要な場面は、照合済み terminal に `acknowledgable_zone_progress_event` を呼ぶ。両関数はパケットの形状を判定し、送信元や pending event との同一性は利用側で確認する。

### 参照ベクタの内訳

| Packet 群 | ケース数 |
|---|---:|
| Admission Committed / Receipt | 40 / 40 |
| ProgressEvent Request / Terminal | 33 / 36 |
| NormalClose Begin / Ready | 43 / 45 |
| SourceRetire / Receipt / Confirm | 48 / 51 / 51 |
| NormalRetirementApplied / Receipt | 54 / 54 |
| SkillHandoff / Ack | 15 / 18 |
| GatherPermit Request / Grant / Release / ReleaseReceipt | 60 / 55 / 55 / 55 |
| GatherPermit RecoveryOffer / RecoveryClaim | 67 / 79 |

計899件に加え、C# の null receipt 1件と公開上限6定数を記録した。最大の有効な event request は C# LiteNetLib で33,228バイト。C++ は NetPacket で実際に書き出した長さを比較する。リースを扱う C# は実時計を読むため、固定の過去・将来・上限をベクタに使用した。C++ は期限の1ms前を許可し、期限と同時刻を拒否する境界も検査する。

### 実行結果

開発コンテナ1個で、次を順に実行した。終了コードは0。両 C# の出力を `cmp` で比較し、一致を確認してから収録ベクタを生成した。

```bash
dotnet build server-cpp/gameshared/tests/reference/Reference.csproj --artifacts-path /build/gameshared-ref-backend -p:GatewayControlCopy=Backend -m:2 -nr:false -p:UseSharedCompilation=false
dotnet /build/gameshared-ref-backend/bin/Reference/debug/Reference.dll --gateway-control /build/gameshared-ref-backend/control.json
dotnet build server-cpp/gameshared/tests/reference/Reference.csproj --artifacts-path /build/gameshared-ref -m:2 -nr:false -p:UseSharedCompilation=false
dotnet /build/gameshared-ref/bin/Reference/debug/Reference.dll --gateway-control /build/gameshared-ref/control.json
cmp /build/gameshared-ref-backend/control.json /build/gameshared-ref/control.json
dotnet /build/gameshared-ref/bin/Reference/debug/Reference.dll server-cpp/gameshared/tests/vectors/reference.json
cmake --build /build/gameshared -j2
ctest --test-dir /build/gameshared --output-on-failure --timeout 45 -j1
```

```text
Build succeeded. 0 Warning(s), 0 Error(s). (Backend 00:00:11.09 / Unity 00:00:12.90)
[5/5] Linking CXX executable gameshared/seamless-gameshared-test
64/74 Test #64: GamesharedReference.GatewayControlPacketValidation ... Passed    0.12 sec
100% tests passed, 0 tests failed out of 74
Total Test time (real) =   6.65 sec
```
