# seamless-progress

C# の `backend/gateway/ProgressServer` を正本とする C++20・libpq の進行データサービス。第1段で起動・停止、DB と JSON の共通部品、監査ログ、比較基盤、2本のヘルス API を実装した。Canonical の43経路のうち業務 API 41本は第1段終了時に 501 へ接続した。群別の担当と受入状態は [API 状態表](implementation-status.md) を参照。

## ビルドと起動

リポジトリルートの PowerShell から実行する。実行ファイルはコンテナ内の `/build/progress/progress/seamless-progress`。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/progress -G Ninja '-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress'
./server-cpp/tools/dev.ps1 cmake --build /build/progress --target seamless-progress seamless_progress_tests seamless_common_tests -j 3
./server-cpp/tools/dev.ps1 ctest --test-dir /build/progress -R '^Progress' --output-on-failure
./server-cpp/tools/dev.ps1 ctest --test-dir /build/progress --output-on-failure
```

- `PROGRESS_RUNTIME_MODE` は `Canonical` または `IsolatedProof`。後者のみ `PROGRESS_ISOLATED_REWARD_PROOF_MODE` を指定できる。`PROGRESS_POSTGRES_CONNECTION_STRING` は Npgsql 形式、`PROGRESS_SERVICE_SECRET` は全 API の認証に使う。
- `PROGRESS_{ITEM,QUEST,SKILL,REWARD}_CATALOG_PATH` で各ファイルを上書きできる。既定の4ファイルはビルド時に実行ファイルと同じディレクトリへコピーする。Canonical では PostgreSQL 16 の V6/V7 の定義・指紋・移行完了状態・カタログと既存行の整合を調べる。IsolatedProof は C# と同じ BaseSql を適用する。
- `PROGRESS_METRICS_HOST` と `PROGRESS_METRICS_PORT` の既定は `127.0.0.1:9185`。DB 初期化前に別ポートで `/metrics` を公開する。E2E の起動判定は `ASPNETCORE_URLS` で指定した API ポートへの TCP 接続。起動ログは `Now listening on: <URL>`。HTTPS 配備では Kestrel の Https エンドポイント、証明書パス・鍵パスを使う。SIGTERM / SIGINT で受付を止めて終了する。
- ランタイムモード不正は `ProgressRuntimeModeInvalid`、DB 初期化失敗は `ProgressStartupUnavailable` で終了 78。必須の接続文字列・秘密の欠落、カタログ読込失敗、不正ポートは診断後に `std::abort()` を使う。Linux の親プロセスから見た SIGABRT を .NET の未処理例外と合わせるため。存在しない Quest パスは `Quest catalog cannot be loaded`、終了 134 相当。
- `PROGRESS_QUEUE_TIMEOUT_SECONDS` は 1～60 秒、既定 3 秒。タイムアウトは待機中に適用する。ディスパッチャはユーザーごとの直列化、同時実行128、保留1,024、追跡32,768、ユーザー当たり保留8を管理する。テストでは時計を差し替えられる。

## ディレクトリと担当

| 場所 | 用途 |
|---|---|
| `src/main.cpp` | 設定、初期化、スキーマ検査、ヘルス、停止 |
| `src/*_api.cpp`、`src/routes.cpp` | 群別の登録関数と未実装時の応答 |
| `include/seamless/progress/` | `Services`、接続プール、トランザクション、カタログ、JSON、ディスパッチャ、監査のインターフェース |
| `src/*_sql.inc`、`src/BaseSql.inc`、`src/CatalogSql.inc`、manifest 等 | C# の評価後の SQL と PostgreSQL スキーマ検査用データ |
| `tests/*_test.cpp`、`tests/compare/` | GoogleTest、C# と C++ の応答・DB 内容の比較 |

次表の行数は第1段の引継ぎ時点の C# 主体ファイルの物理行数。共通の Program.cs と Shared の契約は別に参照する。

| 登録先 | C# 行数 | 担当と難所 |
|---|---:|---|
| `src/normal_api.cpp` | 2,254 | normal、rewards/kill、events、invalidations。集約の保存、コマンド結果、世代とセッション、報酬と監査 |
| `src/trade_api.cpp` | 776 | `/api/progress/session` と `/api/progress/command` は TradeService が処理する。双方のロック順、再送、オファー競合 |
| `src/lifecycle_recovery_api.cpp` | 1,663 | claim の引継ぎ、fencing、再開時の入力と記録の照合 |
| `src/placements_api.cpp` | 497 | switch の一括コミット、prepare 取消、世代照合 |
| `src/guild_friends_api.cpp` | 567 | 操作 ID の再送、招待と参加の競合、スナップショット整合 |

events、placements、lifecycle-recovery、guild、friends は Canonical で登録する。ギルドのヘルスは DB の guild cutover 状態も確認する。

## API を1本実装する手順

1. C# の `Program.cs` と呼び出し先サービス、Gateway 側クライアントを照合し、モード・認証・入力検査・ステータス・応答キー順を確定する。
2. 担当の `register_*_api` で対象の `register_pending_post` を `server.route` に置き換える。ハンドラには `Services&` を参照で渡す。プール、ディスパッチャ、4カタログ、指紋、起動世代、モード、報酬検証フラグ、秘密、メトリクスが利用できる。
3. C# が厳密なキー検査を行う経路は生の本文を `exact_object` へ渡す。型と数値範囲を確認し、C# と同じ順に応答オブジェクトを組み立てて `json_reply` で返す。次はヘルパの使用例。業務上のエラー本文とステータスは経路ごとに正本に合わせる。

```cpp
auto input = exact_object(request.body(), {"UserId"});
if (!input || !input->at("UserId").is_string()) {
    return json_reply(common::http::status::bad_request,
                      boost::json::object{{"Outcome", "InvalidInput"}});
}
std::string user(input->at("UserId").as_string());
```

4. ユーザー単位の要求は `services.dispatcher.run` 内で処理し、受付上限による false をそのサービスの Busy 応答へ変換する。接続リースの内側にトランザクションを置く。以下は DB 読出しの例。実際の操作では C# に従い、実行ゲート、世代・所有者・fencing、advisory lock、記録済み結果を同じ順番で検査する。

```cpp
auto lease = services.pool.acquire();
Transaction tx(lease.get(), true);  // Repeatable Read
auto rows = query(lease.get(),
    "SELECT progress_revision FROM trade_proof.player_root WHERE user_id=$1 FOR UPDATE;",
    {{25, user}});                   // text の OID は 25
auto revision = field(rows, 0, 0);   // SQL NULL または行・列がないときは nullopt
tx.commit();
```

5. 比較要求列を追加して実行し、比較結果を確認した経路の状態を更新する。担当が並行しているときは自分のケースと出力先を使う。

### DB・カタログ・監査

- `Transaction` は未コミットなら破棄時に rollback する。`Param` には OID と nullable なテキスト値を指定する。UUID は 2950、timestamptz は 1184、jsonb は 3802。bytea は `bytea()` と `binary_field()` を使う。`DbError::retryable()` は 40001 / 40P01 を分類する。再実行の可否と回数は呼び出し元サービスの C# に従う。
- `player_store.hpp` はトランザクション内で seed/load/save する。load/save にはドメイン制約を確認する `PlayerValidator` を渡す。`stored_result` は保存済み JSON の不整合を検出すると `schema_failure_flag()` を立てる。
- 現在の `Pool` にはカタログ異常の `mark_catalog_invalid()` と `has_catalog_failure()` がある。既存行とカタログの不整合が判明した経路で異常を記録する。ヘルスはスキーマ・カタログの両フラグを参照し、カタログ異常が既知の場合はモード検査失敗をスキーマ異常として重ねて記録しない。
- C# の型付き読み取りには `typed_field(result,row,column,{許容OID})` を使う。たとえば `ExecuteScalarAsync` の戻り値を `long` に限定する箇所では `{20}` を渡す。NULL・行なしは空の optional、非 NULL の型不一致は現在の接続プールのスキーマ異常を立てて `DbError("42804")` を返す。
- TradeService の `reader.GetInt64(i)` は int2 の session_epoch も読み取れる。整数列を読む NpgsqlDataReader の箇所では `{20,21,23}`（bigint、smallint、integer）を許容し、GetInt32 では変換先の範囲も検査する。対して `ExecuteScalarAsync(...) is long` は bigint のみを許容する。trade-scalar-type は両方の読み取りを C# と照合する。
- Canonical で実行ゲートが未完了の cutover を検出すると、同じ Pool の後続要求もスキーマ異常として停止する。cutover 完了後は新しいプロセスで検査する。
- Canonical 起動時に `Pool::set_canonical_schema` で版と指紋を確定する。起動後の `runtime_allowed` は、C# の `ProgressRuntimeGate.AllowsAsync` と同じ順序で、記録テーブルの存在・版・指紋・PostgreSQL メジャー（16）を毎回照合してから cutover を確認する。照合不一致はスキーマ異常として記録し、各ハンドラの既存の拒否応答を返す。
- 起動時に読み取ったアイテム JSON から `gameshared::parse_items(data,true)` で `Catalogs::item_catalog` を一度構築する。normal と trade はこの定義を参照でき、指紋の計算は既存の JSON を使用する。
- トランザクション内で `Pool::ensure_current_generation(connection, expected)` を呼ぶと、世代を FOR SHARE で確認する。行欠落・型不正ではスキーマ異常を記録し、世代不一致ではフラグを立てず DbError を送出する。テキストパラメータの NUL は PostgreSQL の 22021 として扱い、識別子の途中切断を防ぐ。
- `parse_guid` は GUID の N/D/B/P/X 形式を読み、小文字 D 形式を返す。文字列表記を比較・ハッシュする箇所では元の入力を保持する。
- 操作数と遅延は libpq で実行する SQL コマンドごとに計測する。BEGIN、COMMIT、ROLLBACK は通信量に含める。DB バイト数は Linux の TCP_INFO から取得する。C# 版との測定範囲の違いは [social 群の検証報告](docs/social-report.md#独立レビュー指摘-7-8) を参照。保存失敗は `services.metrics.save_failures.add(1, {operation})` へ記録する。
- コミット後の `audit_command` にはインベントリと装備を合計した before/after を渡す。装備移動で取得数を増やさない。サーバーイベント由来の取得は `audit_event` を使う。共通構造化ログは items の配列とオブジェクトを扱い、入れ子にも禁止キー検査と文字列サニタイズを適用する。

## 比較ケースの追加と並行作業

[比較ランナーの手引き](tests/compare/README.md) に要求列の書式がある。`tests/compare/cases/<群名>.json` に method、path、headers、body を含む要求を追加し、`python server-cpp/progress/tests/compare/run.py <群名>` で実行する。ランナーは使い捨て PostgreSQL 16 を2つ作り、同じ移行・初期データを適用する。応答のステータス、本文、主要ヘッダ、終了後の全ユーザーテーブルを比較し、自分が作ったコンテナを片付ける。

現在の run.py は出力先を環境変数で指定できる。以下は専用 PowerShell セッションで trade を担当するときの例。変数を設定しない場合は第1段と同じ `/build/progress`、`/build/progress-ref` が使われる。

```powershell
$env:PROGRESS_COMPARE_CPP_BUILD = '/build/progress-trade'
$env:PROGRESS_COMPARE_REF_BUILD = '/build/progress-trade-ref'
python server-cpp/progress/tests/compare/run.py trade-envelope
```

- `capture` は応答パスから実装ごとの生の値を取り出し、後続の `${変数名}` に埋め込む。`parallel` 内の子要求は以前のステップで確定した値を使う。
- `generated` は応答内のパスとドメイン名のマップ。たとえば `{"generated":{"TradeId":"trade-id"}}` と指定すると、両実装の生成値の一対一対応を記録し、以後の再出現でも同じ対応を要求する。対象は空でない文字列と整数。本文のほかの部分は元の順序・エスケープを保持して比較する。
- DB 列も同じ対応で比べるときは `PROGRESS_COMPARE_GENERATED_COLUMNS` で compare ディレクトリ相対の JSON を指定する。形式は `{"schema.table":{"column":"trade-id"}}`。未知の対応は差として検出する。移行時刻などを比較対象から外す列は `exclusions.json` に理由とともに書く。
- `PROGRESS_COMPARE_LOG` は標準出力の記録先、`PROGRESS_COMPARE_WORKDIR` は外部コマンドの作業ディレクトリ。生成 ID 対応と出力先指定の記述は復元時に読んだ run.py に基づく。

## 第1段終了時の検証記録

| 試験 | 実行結果 |
|---|---|
| C++ ビルドと単体試験 | 警告なし。Progress 9件、common 16件。出力末尾は `100% tests passed, 0 tests failed out of 25` |
| `python -u server-cpp/progress/tests/compare/run.py` | Canonical V6 のヘルス2本、401、413、404、405、並行ヘルス2件の8要求が一致。両側 `SIGTERM exit 0`、`Compared 43 tables`、終了 0 |
| `python -u server-cpp/progress/tests/compare/run.py pending` | 当時の未実装 normal query は C# 200 InvalidInput、C++ 501 NotImplemented。差を検出し終了 1。業務実装の追加に伴いこの結果は変わり得る |
| 起動異常 | 空 DB、旧スキーマ、DB 接続不可は双方 78。存在しない Quest カタログパスは双方 134 |
| 参照値 | 配布カタログの指紋は C# 実測と一致。構造化ログは items 内の日本語と制御文字の出力、入れ子の禁止キー拒否を C# で照合 |
| 起動 E2E | IsolatedProof で別 working directory から TCP と /health を確認。`Failed: 0, Passed: 1, Skipped: 0, Total: 1` |

```powershell
./server-cpp/tools/run-e2e.ps1 -ProgressExe /build/progress/progress/seamless-progress -Filter 'FullyQualifiedName~ProgressCatalogPathE2ETests.DefaultRewardCatalogLoadsBesideExecutableFromUnrelatedWorkingDirectory'
```

第1段の検証範囲外は V7 の実起動、TLS 配備、業務コマンドの負荷・取引の不変条件、既存プレイヤーデータの save/load 相互運用。上表は引継ぎ時の記録で、進行中の群別実装や比較ランナーの拡張に対する再試験結果は含まない。

### ASP.NET の JSON 応答

C# の HTTP JSON 設定は `Program.cs:44` の `PropertyNamingPolicy` 変更と ASP.NET の既定エンコーダを使用する。DTO の JSON 応答には `<seamless/progress/aspnet_json.hpp>` の `aspnet_json_reply(status, value)` を使う。オブジェクトは C# のプロパティ順で組み立てる。許可された BMP 文字は UTF-8 のまま書き、補助平面は大文字のサロゲートペアにする。引用符とバックスラッシュには短いエスケープを使い、<、>、&、+、' はそのまま書く。整数を十進で、double を最短の往復可能な桁で書き、JSON null を保持する。

| 対象 | 経路 | C# の JSON 応答 |
|---|---|---|
| ヘルス | /health | ProgressReadiness.CheckAsync の `Results.Ok`、`Results.Json` |
| ギルドのヘルス | /health/guild | GuildHealthAsync の `Results.Ok` |
| 取引 | /api/progress/ の session、command | `Results.Ok`、本文付き `Results.BadRequest` |
| 通常進行 | /api/progress/ の rewards/kill、events、normal/session、normal/query、normal/command、normal/recorded-command、normal/recovered-gather、invalidations/read、invalidations/ack | `Results.Ok`、入力検査時の本文付き `Results.BadRequest` |
| 回復 | /api/progress/lifecycle-recovery/ の claims/create、claims/current-consumer、claims/checkpoint、claims/takeover、claims/terminal-cleanup-takeover、claims/complete、completions/query、lifecycle/inspect、lifecycle/advance-close、lifecycle/advance-switch、lifecycle/prepared-cancel、recovered-events/lease、recovered-events/submit、recovered-gather/lease、recovered-gather/query | `Results.Ok`、claims/current-consumer の入力検査時の本文付き `Results.BadRequest` |
| 配置 | /api/progress/placements/ の prepare、activate、close、switch、prepared/cancel、orphan/close | `Results.Ok` |
| ギルド | /api/guild/ の create、accept-invite、leave、kick、recorded-command、own-snapshot、invite-eligibility | GuildResult の `Results.Ok`、`Results.Json` |
| フレンド | /api/friends/ の command、read | FriendResult の `Results.Ok`、本文付き `Results.BadRequest` |

HTTP 本文を既定設定の `JsonSerializer` で直接書く経路は 0 件。ギルド応答の 1 MiB 判定は GuildResult 内で既定設定のバイト数を測る。明示的な本文なしのステータス応答は `common::response`、/metrics は Prometheus のテキスト形式を使う。DB 保存 JSON、監査ログ、ハッシュ入力、サイズ測定で C# が既定設定や個別の設定を使うコードは各箇所の規則に従う。既存の `json_reply` は既定設定のエスケープ規則を維持する。

C# の実測は ASP.NET minimal API に `PropertyNamingPolicy = null` を設定し、`Results.Ok`、`Results.Json`、`Results.BadRequest` の本文を HTTP で取得した。`ProgressAspNetJson.MatchesMeasuredHttpResponseBytes` のベクタには BMP、補助平面、制御文字、引用符、バックスラッシュ、HTML に用いる記号、整数と double、null、ネストしたプロパティの順序を含む。BMP のエスケープ範囲は .NET 10 の `JavaScriptEncoder.UnsafeRelaxedJsonEscaping.WillEncode` から採取した。

### ASP.NET の DTO 本文を受け取る経路

DTO を引数に取る POST は `std::string utf8; if (auto error = read_json_body(req, utf8)) return common::response(*error);` のあと、utf8 を各 DTO の規則で解析する。Content-Type と charset の先行判定、UTF-8 BOM の除去、UTF-16 などからの変換を共有する。C# の Program.cs で該当する経路は以下のとおり。

| 共通プレフィックス | DTO バインドを使う POST の末尾 |
|---|---|
| /api/progress/ | session、command、rewards/kill、events、normal/session、normal/query、normal/command、normal/recorded-command、normal/recovered-gather、invalidations/read、invalidations/ack |
| /api/progress/lifecycle-recovery/ | claims/create、claims/checkpoint、claims/takeover、claims/terminal-cleanup-takeover、claims/complete、completions/query、lifecycle/inspect、lifecycle/advance-close、lifecycle/advance-switch、lifecycle/prepared-cancel、recovered-events/lease、recovered-events/submit、recovered-gather/lease、recovered-gather/query |
| /api/progress/placements/ | prepare、activate、close、switch、prepared/cancel、orphan/close |
| /api/guild/ | create、accept-invite、leave、kick、recorded-command、own-snapshot、invite-eligibility |
| /api/friends/ | command、read |

`POST /api/progress/lifecycle-recovery/claims/current-consumer` は HttpRequest を ReadCurrentConsumerLookupAsync で個別に読む。GET の /health と /health/guild は本文をバインドしない。

#### 出現順を保った DTO バインド

共通 API は `<seamless/progress/json.hpp>` にある。

1. ASP.NET の DTO 引数を取る経路は `read_json_body` のあと `parse_dto_json(utf8)` を呼ぶ。返る `DtoValue` は入力を参照するため、バインド終了まで `utf8` を保持する。構文エラーや DTO の変換失敗は `common::response(common::http::status::bad_request)` を返す。本文は空になる。
2. `bind_dto_object(*root, visitor)` は復号したプロパティ名と `const DtoValue&` を出現順で渡す。`dto_name(key, "ProtocolVersion")` で大文字小文字を区別せず照合する。未知のメンバーは visitor で `true` を返して読み飛ばす。既知のメンバーは出現ごとに型を検証し、成功値を DTO に代入する。正常な重複では最後の値が残る。入れ子のオブジェクトを読むときは、出現ごとに C# と同じ初期値から新しく構築する。
3. DTO の宣言型で `dto_int32`、`dto_int64`、`dto_uint64`、`dto_bool`、`dto_string`、`dto_guid`、`dto_enum`、`dto_date_time` を選ぶ。`dto_nullable` と `dto_array` は型変換関数を使って nullable 値と配列を読む。`dto_string(value, optional<string>&)` は null を保持し、`string&` 版は null を空文字列へ変換する。DTO が文字列を持ち、アプリが後で `int.Parse`、`InputRules` 等を実行する場合、visitor では文字列のまま読み、既存の検証・応答はバインド後に行う。
4. `normal` と `lifecycle` の `normal_dto.hpp` 利用箇所では、`boost::json::parse` した要求オブジェクトを渡す形式から、`parse_dto_json` した要求を受ける visitor に切り替える。DTO の初期値・型を C# 宣言から決め、既存処理が読む正規化済み `boost::json::object` は visitor の出力として維持できる。`trade` はバインド後の入力検証とハッシュ生成へ同じ型の値を渡す。`guild` / `friends` はそれぞれの DTO 宣言に応じて同じ手順を使う。`placements` の 6 経路はこの方式を使用する。
5. `current-consumer` のように C# が `JsonDocument` と `HasExactProperties` を明示的に使う経路は、同一階層のキー集合を `dto_exact_properties` で検査する。`mismatch` は経路固有の入力エラー、列挙中に名前を復号できない `invalid_name` は空本文の HTTP 500 に対応する。`GetRawText()` と同じ段階で `dto_valid_raw_utf8` を使い、復号できない本文も空本文の HTTP 500 にする。大文字小文字を区別する `dto_name(key, canonical, false)`、引用符付き数値を拒む `dto_int32/64/uint64(value, out, false)` を選び、この経路の個別の本文取得とエラー応答を維持する。

`parse_dto_json` はコメント、末尾カンマ、同一本文中の追加 JSON、65 階層目を拒む。既知の文字列の不正 UTF-8 / UTF-16 エスケープはバインドエラーになる。未知の値は復号されない。通常の DTO では、UTF-8 が不正な名前は未知の名前として扱い、復号できない UTF-16 エスケープを含む名前はバインドエラーになる。符号付きの引用数値は先頭の `+` と複数の先頭ゼロを受理する。符号なしの引用数値は数字だけを受理する。整数は小数点、指数、空白、範囲超過を拒む。enum の数値は基底型の範囲で受理し、名前や引用数値を拒む。GUID は D 形式を受理して小文字にそろえる。日時は実行環境のローカルタイムゾーンを使い、100 ns 単位の小数部と UTC・ローカル・オフセット・タイムゾーンなしを表現する。`DateTimeOffset` はオフセット付きとして保持する。

ASP.NET 参照ベクタを再採取するコマンドを示す。テストは UTC で応答ステータスと本文を照合する。

```powershell
./server-cpp/tools/dev.ps1 env TZ=UTC dotnet run --project server-cpp/progress/tests/binding-probe/BindingProbe.csproj --artifacts-path /build/progress-binding-ref -- server-cpp/progress/tests/binding-probe/vectors.json
./server-cpp/tools/dev.ps1 ctest --test-dir /build/progress-binding -R ProgressDtoBinding --output-on-failure -j2
```

比較ケース trade-media は両経路のヘッダー欠落、空本文、media の大小文字とパラメータ、application/*+json、UTF-8 と UTF-16（LE/BE、BOM）、未対応 charset を両実装に送る。C# のこのバインドでは、本文付きの text/plain と text/example+json は 415、application/json;charset=bad および引用符付き charset="utf-8" は 500 となる。
