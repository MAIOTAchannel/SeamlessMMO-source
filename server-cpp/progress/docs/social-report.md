# ProgressServer C++ social 群 検証報告

guild と friends の POST 9 経路を実装した。既存のギルドヘルスチェックを含む以下の 10 経路で、C# 版と HTTP 応答を比較した。Canonical V6 の比較では、各要求列の実行後に全 43 表を照合した。

| 経路 | 状態 | 主な照合内容 |
|---|---|---|
| GET /health/guild | 既存実装・比較一致 | 利用可能、ランタイムゲート保持中、保存結果破損後 |
| POST /api/guild/create | 実装・比較一致 | 生成 ID、Unicode、再送、破損結果 |
| POST /api/guild/accept-invite | 実装・比較一致 | 参加、並行再送、同じギルドへの参加競合、古い fencing token |
| POST /api/guild/leave | 実装・比較一致 | マスター交代、解散、再送、除名との競合 |
| POST /api/guild/kick | 実装・比較一致 | 権限、対象なし、再送、脱退との競合 |
| POST /api/guild/recorded-command | 実装・比較一致 | 未記録、入力の競合、破損結果、世代変更 |
| POST /api/guild/own-snapshot | 実装・比較一致 | メンバー順、解散後の所属なし、古い fencing token |
| POST /api/guild/invite-eligibility | 実装・比較一致 | 権限、対象の所属、定員、古い fencing token |
| POST /api/friends/command | 実装・比較一致 | 操作順序、相互申請、上限、結果の一意性 |
| POST /api/friends/read | 実装・比較一致 | フレンド一覧、認証、古い fencing token |

## 実装

- DTO の逆直列化には Progress の共通バインダーを使用した。キーの比較、重複したプロパティの逐次検証、文字列になった数、エラー本文は C# の HTTP 応答と比較した。
- C# と同じ user / pair / guild ロック、consumer fencing、結果の比較と記録を移植した。
- 共通の aspnet_json_reply を追加した。既存の json_reply の符号化も単体テストで確認した。共通 README に Program.cs の 43 経路の応答生成方式を記載した。BMP の日本語は UTF-8、補助平面は大文字 16 進のサロゲートペアにする。引用符、バックスラッシュ、短縮された制御文字、HTML 記号、数と null、プロパティ順序を実測した。BMP のテーブルは .NET 10 の ASP.NET が使用するエンコーダーの WillEncode の実測値を圧縮したもの。

## 実行記録

コマンドはリポジトリ直下の PowerShell から実行した。コマンド内の `/build` と `/src` は開発コンテナ内のパス。以下は実装時に取得した記録。

### C# の期待値

下記のオラクルは実測時に開発コンテナのビルド用ボリュームに置いた検証用プロジェクト。

```powershell
./server-cpp/tools/dev.ps1 bash -ec 'dotnet build backend/gateway/ProgressServer/ProgressServer.csproj --artifacts-path /build/progress-social-ref -m:2 -v:q; dotnet build backend/gateway/ProgressSchemaMigration/ProgressSchemaMigration.csproj --artifacts-path /build/progress-social-ref -m:2 -v:q'
./server-cpp/tools/dev.ps1 dotnet run --project /build/progress-social-ref/social-oracle/oracle.csproj -v:q
./server-cpp/tools/dev.ps1 dotnet run --project /build/progress-social-ref/reply-oracle/oracle.csproj -v:q
```

```text
Guild 40c83083d5c30dbe043a20eb5fc62ce4914cb927e1027f1f070f61df80d32876 valid=True
Friend 46b6c58fb322d2c921b3a7f84977fc20be7f38864068647d9eb763d4f7eec5c3 valid=True
```

ハッシュと純粋なドメイン検証は C# の実サービスの非公開メソッドをリフレクションで実行した。HTTP の符号化は Progress と同じ JSON 設定で Results.Ok、Results.Json、Results.BadRequest の応答ボディを取得した。照合した HTTP 応答の期待値は [aspnet_json_test.cpp](../tests/aspnet_json_test.cpp) に収録した。C# 初回コンパイルには担当外 Unity 共有コードの nullable 警告 95 件があった。C++ の警告は別に確認した。

### 通常ビルド・単体テスト

共有ツリーをステージに取得してから開発コンテナで実行した。ステージ上の gameshared のソースの更新時刻を更新し、コピー時に維持されていた更新時刻による古いオブジェクトを再構築した。

```powershell
./server-cpp/tools/dev.ps1 bash -ec 'cp -a /src/server-cpp/. /build/progress-social/work/server-cpp/; cmake -S /build/progress-social/work/server-cpp -B /build/progress-social -G Ninja "-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress"'
./server-cpp/tools/dev.ps1 bash -ec 'touch /build/progress-social/work/server-cpp/gameshared/src/dotnet_text.cpp; cmake --build /build/progress-social -j2; ctest --test-dir /build/progress-social --output-on-failure'
```

```text
[49/50] Linking CXX executable progress/seamless-progress
[50/50] Linking CXX executable progress/seamless_progress_tests
110/110 Test #110: ProgressDtoBinding.MatchesAspNetReferenceVectors ... Passed
100% tests passed, 0 tests failed out of 110
Total Test time (real) =   5.16 sec
```

この実行の C++ 出力に warning はなかった。

### 比較・並行要求・相互運用

各比較の直前に開発コンテナの `free -h` で空きメモリを確認した。比較基盤に渡した環境変数と要求列は以下のとおり。

```powershell
$env:PROGRESS_COMPARE_PREBUILT = '1'
$env:PROGRESS_COMPARE_CPP_BUILD = '/build/progress-social'
$env:PROGRESS_COMPARE_REF_BUILD = '/build/progress-social-ref'
$env:PROGRESS_COMPARE_WORKDIR = (Get-Location).Path
$env:PROGRESS_COMPARE_REF_DB_NAME = 'progress-social-ref-db'
$env:PROGRESS_COMPARE_CPP_DB_NAME = 'progress-social-cpp-db'
$env:PROGRESS_COMPARE_REF_LISTEN = '7181'
$env:PROGRESS_COMPARE_CPP_LISTEN = '7182'
$env:PYTHONUTF8 = '1'

$env:PROGRESS_COMPARE_GENERATED_COLUMNS = 'social-generated-columns.json'
python -u server-cpp/progress/tests/compare/run.py social-create
Remove-Item Env:PROGRESS_COMPARE_GENERATED_COLUMNS
python -u server-cpp/progress/tests/compare/run.py social-open social-binding social-close
python -u server-cpp/progress/tests/compare/run.py social-switch-ref social-open social-switch-cpp social-binding social-close
python -u server-cpp/progress/tests/compare/run.py social-open social-switch-ref social-binding social-close
```

social-create では PROGRESS_COMPARE_GENERATED_COLUMNS=social-generated-columns.json を使用した。SQL fixture はテスト DB ごとの時計由来の時刻を正規化し、実行前後とも実 DB の schema を使用した。比較ツールは HTTP ステータス、JSON と 43 表を照合する。Prometheus は 4 指標の公開有無を検査した。

- create は 8 HTTP 応答と 3 fixture が一致。作成、Unicode とエスケープ、作成の再送、明示的な結果の取得、壊れた保存結果と health を確認した。
- native は 140 HTTP 応答と 15 fixture が一致。9 POST 経路の認証、余分なキー、壊れた JSON、誤った型と範囲、古い fencing token、符号付き数値文字列、先行する不正な重複キーを照合した。health は ready と unavailable の両方を照合した。
- 並行要求は同一ユーザーの再送 6 並行×4 波、同一ギルドに別のユーザーが入る競合、別ユーザーによる相互フレンド申請の両順序を照合した。競合では比較基盤の withLock を使って獲得順を制御し、ギルドのメンバーと採番、フレンド関係が1行、対象の各結果が1行であることを両 DB で SQL 確認した。リビジョンの最大値を超えた要求の後に、状態と結果行が変更されていないことも確認した。

```text
MATCH fixture Reverse acquisition preserves one pair and distinct durable outcomes ('ok', 'DO\n')
MATCH fixture No pair or result committed on revision overflow ('ok', 'DO\n')
MATCH fixture Use one timestamp per test database for nondeterministic social write times ('ok', 'DO\n')
SIGTERM exit 0
SIGTERM exit 0
Compared 43 tables
```

C# → C++、C++ → C# はどちらも 140 HTTP 応答、15 fixture、全 43 表が連続稼働した C# 版と一致した。前半ではギルド参加とフレンド申請を書き込み、途中でアプリを切り替え、同じ DB を後半の読み取り・再送・変更に使用した。比較後に docker ps -a --filter name=progress-social が空であることを確認した。

```text
C# → C++
Switch baseline=ref candidate=ref
Switch baseline=ref candidate=cpp
SIGTERM exit 0
SIGTERM exit 0
Compared 43 tables

C++ → C#
Switch baseline=ref candidate=ref
SIGTERM exit 0
SIGTERM exit 0
Compared 43 tables
```

試験した競合ではデッドロックによる取りこぼしは観測されなかった。デッドロックエラーを注入した場合は未検証。C# の GuildProgressService / FriendProgressService は SQLSTATE 40001 / 40P01 を含む DB 例外に対して Unavailable を返す。

経路別の検証事項は [実装状況](../implementation-status.md) を参照。

### ASan / UBSan

開発コンテナの available は 12 GiB。GCC 14.2 で Progress 実行ファイルと単体テストをリンクした。

```powershell
./server-cpp/tools/dev.ps1 bash -ec 'free -h; cmake -S /build/progress-social/work/server-cpp -B /build/progress-social/asan -G Ninja "-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress" -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug; cmake --build /build/progress-social/asan --target seamless-progress seamless_progress_tests -j2; ASAN_OPTIONS=halt_on_error=1:detect_leaks=1 UBSAN_OPTIONS=halt_on_error=1:print_stacktrace=1 ctest --test-dir /build/progress-social/asan -R "^Progress" --output-on-failure'
```

```text
[138/140] Linking CXX executable progress/seamless_progress_tests
[140/140] Linking CXX executable progress/seamless-progress
27/27 Test #30: ProgressDtoBinding.MatchesAspNetReferenceVectors ... Passed
100% tests passed, 0 tests failed out of 27
Total Test time (real) =   1.97 sec
```

### 追加の境界・競合ケース

引き継ぎで残った social-edge.json は、不可逆な Ready の巻き戻しを除き、既知の ID を使う fixture と、同一ユーザーの直列化を考慮した競合ケースに修正した。生成 ID を伴う実際の Create は social-create で検証している。

未記録の RecordedCommand で Name が null の場合、移植元は結果を先に照会して 200 NotRecorded を返す。C++ のハッシュ計算を同じ位置へ移して差を解消した。通常 Create の null 名に対する 500 も比較一致した。追加ケースでは世代変更時の 503、除名と脱退の両順序、上限と再送、UTF-16LE BOM とメディアタイプ、Unicode プレイヤー ID を照合した。

- social-edge は 52 HTTP 応答、14 SQL fixture、全43表が一致。
- social-open と social-db-invariants を通した比較は 71 HTTP 応答、11 SQL fixture、全43表が一致。フレンド上限の最後の1枠に関する競合は、両 DB で100件のフレンドと二つの結果を SQL で検査した。

```powershell
python -u server-cpp/progress/tests/compare/run.py social-open social-db-invariants
python -u server-cpp/progress/tests/compare/run.py social-edge
./server-cpp/tools/dev.ps1 bash -ec 'cmake --build /build/progress-social --target seamless-progress seamless_progress_tests -j2; ctest --test-dir /build/progress-social -R "^Progress" --output-on-failure'
```

比較には作業用の写しを使用した。上記のケース名でリポジトリから読み込める要求列と、比較した写しが同じバイト列であることを確認した。最終 C++ ファイルもリンク済みのステージから反映し、cmp と cmake --build で確認した。

```text
MATCH guild/recorded-command unrecorded with null Name returns NotRecorded 200
MATCH RecordedCommand rejects generation change 503
SIGTERM exit 0
SIGTERM exit 0
Compared 43 tables

MATCH fixture Concurrent accepts leave exactly 100 friends and two durable outcomes ('ok', 'DO\n')
SIGTERM exit 0
SIGTERM exit 0
Compared 43 tables

[40/41] Linking CXX executable progress/seamless-progress
[41/41] Linking CXX executable progress/seamless_progress_tests
100% tests passed, 0 tests failed out of 27
Total Test time (real) =   0.14 sec

ninja: no work to do.
```

### 最終修正後の ASan / UBSan

```powershell
./server-cpp/tools/dev.ps1 bash -ec 'cmake --build /build/progress-social/asan --target seamless-progress seamless_progress_tests -j2; ASAN_OPTIONS=halt_on_error=1:detect_leaks=1 UBSAN_OPTIONS=halt_on_error=1:print_stacktrace=1 ctest --test-dir /build/progress-social/asan -R "^Progress" --output-on-failure'
```

```text
[32/33] Linking CXX executable progress/seamless-progress
[33/33] Linking CXX executable progress/seamless_progress_tests
27/27 Test #30: ProgressDtoBinding.MatchesAspNetReferenceVectors ... Passed
100% tests passed, 0 tests failed out of 27
Total Test time (real) =   1.20 sec
```

## 実装上の差と未検証項目

- C# の DB テストから、通常の永続化、ロール・上限、二重送信、世代変更、保存結果の破損、複数ユーザーが競合するケースを移した。未検証項目は、保存結果の破損に関する C# Theory の全組み合わせ、PostgreSQL のデッドロックエラーを注入した場合の挙動、Prometheus のカウンター値の一致。
- C# が Npgsql で連結して送る一部の SQL を、C++ では libpq のパラメーター付き文として同一トランザクション内で個別に発行する。比較では HTTP 応答と全 43 表が一致した。DB へのラウンドトリップ数と実行時間の一致は未検証。

## 独立レビュー指摘 7-8

### 指摘 7 — 修正済み

C# の起動時検査は `string.IsNullOrWhiteSpace` を使う。実行した .NET プローブでは NBSP、改ページ、NEL、全角空白を含む空白列が空白と判定され、ゼロ幅スペースと `NBSP + x` は空白と判定されなかった。旧 C++ の起動時検査は ASCII のスペース、タブ、CR、LF だけを空白としていた。起動時の秘密の検査を gameshared の .NET 互換関数に切り替え、`ProgressRequestPolicy.StartupSecretUsesDotnetWhitespace` で回帰を検査した。C# の Ordinal 比較と C++ の文字列等価比較はいずれも定数時間を保証しない。受理した秘密はそのままヘッダーの比較に用いる。

### 指摘 8 — 計測範囲を修正し、残る差を記録

実際の `ProgressTrafficMetrics` と参照版の Npgsql を使い、専用 PostgreSQL 16 に TCP で接続して操作ごとにスナップショットの差を取得した。コマンド件数とヒストグラムの件数は同じ値だった。次は実行時の差分で、バイト数はこの構成での観測値。

```powershell
./server-cpp/tools/dev.ps1 bash -ec 'dotnet run --project /build/progress-social-traffic-probe/probe.csproj --no-launch-profile -- "$1"' probe $testDbPort
```

```text
SELECT 1: commands=1 duration_count=1 read=79 write=54
SQL batch SELECT 1; SELECT 2: commands=1 duration_count=1 read=152 write=103
Server error: commands=1 duration_count=1 read=77 write=58
Client parameter validation error: commands=0 duration_count=0 read=0 write=0
BeginTransaction: commands=0 duration_count=0 read=0 write=0
First SELECT in transaction: commands=1 duration_count=1 read=96 write=108
Rollback: commands=0 duration_count=0 read=20 write=14
Dispose active transaction: commands=0 duration_count=0 read=20 write=14
Commit: commands=0 duration_count=0 read=18 write=12
Pool return: commands=0 duration_count=0 read=0 write=0
Other pool: commands=0 duration_count=0 read=0 write=0
```

新規接続の `Open` は 0 件、読み取り 10845 バイト、書き込み 3810 バイトだった。C# の BEGIN は最初の SQL とともに送信された。C++ 側では送信前のパラメーター検査、BEGIN、COMMIT、ROLLBACK をコマンド数と時間の対象から外し、トランザクション制御の通信量を計測した。Prometheus の HELP も C++ の計測内容に合わせた。

| メトリクス | C# の意味 | C++ の意味 | 切り替え前後に残る差 |
|---|---|---|---|
| `progress_postgres_commands_total{outcome="observed"}` | 名前付き Progress プールの Npgsql 操作時間イベント数。実行成功・サーバーエラーを含む | Progress プールの libpq SQL 実行数。実行成功・サーバーエラーを含み、トランザクション制御と送信前のパラメーター検査を除く | C# の1回のバッチを C++ で複数回に分ける経路は、C++ 側で複数件になる。どちらも成功率を示すラベルを持たない |
| `progress_postgres_duration_seconds` | 名前付き Progress プールの Npgsql 操作時間のヒストグラム。遅延送信した BEGIN を最初の操作に含み得る | libpq SQL 呼び出し前後の経過秒。BEGIN、COMMIT、ROLLBACK を除く | 操作境界とドライバーの処理が異なり、バッチ分割数も変わる。件数、合計、パーセンタイルの数値互換は未検証 |
| `progress_postgres_bytes_total{direction="read"/"write"}` | 名前付きプールの Npgsql の読み書きイベントのバイト数。初回接続、SQL、トランザクション制御で増加 | libpq の SQL とトランザクション制御の前後で採取した Linux TCP_INFO のペイロード差分。対応カーネルでは送信ペイロードから再送を除き、旧カーネルでは ACK 済み累計を使用 | C++ は接続確立時を計測せず、TCP_INFO を利用できない接続は対象外。TCP とドライバーで測定点が異なるため、プロトコル、バッファリング、TLS、旧カーネルの ACK の時機に依存する |

### 回帰試験と最終確認

C++ の試験は専用 PostgreSQL の接続文字列を `PROGRESS_TEST_METRICS_CONNECTION_STRING` に設定した。トランザクション制御の件数除外、サーバーエラーの件数計上、クライアント拒否の件数除外、COMMIT とデストラクターの ROLLBACK の通信量増加を検査した。接続文字列なしの通常起動では DB 接続を必要とするこのテストはスキップする。

```powershell
./server-cpp/tools/dev.ps1 bash -ec 'cmake --build /build/progress-social --target seamless-progress seamless_progress_tests -j2'
# 開発コンテナで専用 PostgreSQL の接続設定を渡した状態で実行
ctest --test-dir /build/progress-social --output-on-failure -R "^(ProgressRequestPolicy|ProgressTrafficMetrics)"
cmake --build /build/progress-social -j2
ctest --test-dir /build/progress-social --output-on-failure
```

```text
[68/70] Linking CXX executable progress/seamless_progress_tests
[70/70] Linking CXX executable progress/seamless-progress
100% tests passed, 0 tests failed out of 4
Total Test time (real) =   0.06 sec

97/113 Test #97: ProgressTrafficMetrics.SeparatesCommandsFromTransactionTransport ... Passed
100% tests passed, 0 tests failed out of 113
Total Test time (real) =   3.21 sec
```
