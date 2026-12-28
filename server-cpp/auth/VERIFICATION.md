# C++ AuthServer 検証結果

`seamless-auth` に Register、Login、ValidateToken、HTTP 状態 API、SQLite と管理 CLI、レート制限、接続元判定、v3 トークン、監査ログ、6 系列の Auth メトリクス、TLS およびシグナル停止を実装した。protobuf は既存の `backend/Protos/Auth/auth.proto` から生成する。

## 開発コンテナでの実行結果

| コマンド | 終了コードと出力末尾 |
| --- | --- |
| `./server-cpp/tools/dev.ps1 bash -lc 'cmake -S server-cpp -B /build/auth -G Ninja -DSEAMLESS_ONLY_MODULES="common;auth"'` | 0。 `Build files have been written to: /build/auth` |
| `./server-cpp/tools/dev.ps1 cmake --build /build/auth --target seamless-auth seamless_auth_tests seamless_common_tests seamless_common_interop -j 2` | 0、C++ 警告 0。 `[21/21] Linking CXX executable auth/seamless_auth_tests` |
| `./server-cpp/tools/dev.ps1 ctest --test-dir /build/auth/auth -R ^Auth --output-on-failure` | 0。 `100% tests passed, 0 tests failed out of 11` |
| `./server-cpp/tools/dev.ps1 ctest --test-dir /build/auth/common --output-on-failure` | 0。 `100% tests passed, 0 tests failed out of 13` |
| `./server-cpp/tools/dev.ps1 bash server-cpp/auth/tests/compare/run.sh` | 0。 `PASS 55 reference comparisons and both interoperability directions` |
| `./server-cpp/tools/dev.ps1 bash server-cpp/auth/tests/runtime.sh` | 0。 `PASS PKCS12 TLS, hostname validation, TERM shutdown (exit 0)` |

C++ ビルドは上のターゲット指定を `bash -lc` 内で CTest と連続実行した。初回の C# 参照版ビルドでは既存の `AuthGrpcService.cs:251` の nullable 警告 CS8604 が 1 件出た。

比較では同一のポート・環境設定を使い、実装ごとに独立した DB で同じ操作を実行した。RPC は C# の `Grpc.Net.Client.Web` を HTTP/1.1 に固定した。主要な HTTP ヘッダー、gRPC ステータスとメッセージ、protobuf フィールドを比較した。時刻・ID は形式と整合性を確認し、ヒストグラムの経過時間値は比較から除いた。

| 項目 | 結果 |
| --- | --- |
| 登録、NOCASE 重複、ログイン成功 | 一致。登録・ログインの user ID は同じで、authSessionId は呼び出しごとに異なる |
| 誤パスワード、ログイン制限、登録制限 | 一致。ログインは 10 回失敗後の 11 回目を拒否、登録は重複 1 回と無効入力 19 回の後に拒否 |
| ValidateToken | 正常、期限切れ、署名改ざん、別秘密の全ケースで一致 |
| HTTP | `/`、`/healthz`、`/readyz`、`/api/auth/stats`、`/metrics` が一致。CORS preflight は両版とも許可ヘッダーなしの 405 |
| SQLite 障害 | users テーブルを一時改名し、両版の liveness 生存、readiness 503、Login の gRPC 2 とメッセージを確認 |
| 監査ログ、接続元 | 39 行のイベント項目を比較。未信頼の X-Forwarded-For で制限を回避できないことを確認 |
| SQLite・トークン相互運用 | C# 作成 DB で C++ がログイン、C++ 作成 DB で C# がログイン。両版が相手の v3 トークンを検証し、C# の AuthTokenCodec でも C++ の発行トークンの claims を検証 |
| TLS と構成 | PEM・PKCS#12 の信頼済み HTTPS、名前不一致拒否、SIGINT・SIGTERM の終了 0。設定拒否 5 ケースで待ち受け前に終了 78 |

## common の追加変更と実測

`grpc_web.cpp` の要求フレーム診断を応答フレームの解析と分けた。起動済み C# の `/auth.v1.AuthService/Login` に `Content-Type: application/grpc-web` を付けて HTTP/1.1 POST し、次の応答を得た。従来の common はすべて本文トレーラーの status 3 だった。変更後はすべて HTTP 200、Content-Length 0 で、次の値を HTTP ヘッダーに返す。

| 本文の 16 進表記 | grpc-status | grpc-message |
| --- | --- | --- |
| 空、`00`、`000000000278` | 13 | Incomplete message. |
| `00000000000000000000` | 13 | Additional data after the message received. |
| `0100000000`、grpc-encoding 省略 | 13 | Request did not include grpc-encoding value with compressed message. |
| `0200000000` | 2 | Exception was thrown by handler. |
| `00000000010f` | 2 | Exception was thrown by handler. |

型付きハンドラーの protobuf 解析失敗とハンドラー例外の扱いを同じステータス 2 に統一した。例外の詳細は返さない。Auth の SQLite エラーも同じ HTTP ヘッダー経路を使う。`GrpcStatus` に `trailers_only` を加え、登録 API のシグネチャは維持した。試験 2 件を追加し、既存テストの本文不足時のアサーション 3 行を更新した。

既存 common 相互運用スクリプトは出力パスを置換して再実行し、終了 0。双方向の binary・text と TLS が通った。末尾は `C++ HTTPS: trusted peer accepted and untrusted peer rejected`。

```powershell
./server-cpp/tools/dev.ps1 bash -lc 'sed -e s@/build/common-ref/interop@/build/auth-ref/common-interop@g -e s@/build/common/common/seamless_common_interop@/build/auth/common/seamless_common_interop@g server-cpp/common/tests/interop/run.sh | bash'
```

## E2E と配備への引き継ぎ

- 実行ファイルは `/build/auth/auth/seamless-auth`。ポート既定値は TCP 7070。空きポートを `AUTH_PORT` で渡せる。標準出力の `AuthServer starting:` は待ち受け前に出るため、起動完了には `Now listening on:` または `/readyz` の 200 を使う。
- E2E は環境を明示し、一時の書き込み可能な `AUTH_DB_PATH` を使う。Production では Gateway と同じ `AUTH_TOKEN_SECRET` が必要。Ingress 終端の k8s 構成は `AUTH_TLS_TERMINATED_BY_PROXY=true`。実 IP を使う配備では信頼する直近プロキシの CIDR を明示する。
- Linux イメージの実行時依存は libsqlite3、OpenSSL、Boost.JSON/URL、libprotobuf、C++ ランタイム。現行の書き込み可能な `/data`、非 root、永続 SQLite、単一レプリカ、HTTP probe の契約を継続する。PKCS#12 使用時は Linux の memfd と `/proc/self/fd` が必要。PEM は `AUTH_TLS_CERT_PATH` と `AUTH_TLS_KEY_PATH` を渡す。
- Windows 証明書ストアは Linux で設定エラー 78。Windows の private runtime 名前付きパイプは対象外で、TERM/INT を使用する。`/metrics` は要求された Auth 6 系列を返す。.NET ランタイム標準の追加系列は含まない。
- 有効な圧縮エンコーディングの要求、その他の Kestrel 固有 HTTP 挙動、Unicode 文字全域の照合、Unity Server のビルド済み成果物と k8s 実環境は未検証。管理 CLI は SQLite を使用した C++ 単体テストで確認し、C# CLI との全出力比較は未実施。

## C# E2E の Auth 差し替え（2026-11-22）

`-AuthExe` でコンテナ内の `/build/auth/auth/seamless-auth` を `SEAMLESS_E2E_AUTH_EXE` に渡した。ZoneManager、Progress、Gateway は既存の C# 版を起動した。共有の `/build/e2e` を使用するため2回の実行は直列とし、絞り込みの終了コード 0 を確認後に全体試験を1回実行した。

`TestCluster.Start()` から Auth を起動するクラスのうち、認証とその下流を直接検証する `AuthMetricsE2ETests`、`AuthToGatewayE2ETests`、`UnityAuthClientE2ETests`、`UnityAuthSessionE2ETests` を絞り込んだ。

```powershell
./server-cpp/tools/run-e2e.ps1 -AuthExe /build/auth/auth/seamless-auth -Filter 'Hosting!=ManagedArtifact&(FullyQualifiedName~AuthMetricsE2ETests|FullyQualifiedName~AuthToGatewayE2ETests|FullyQualifiedName~UnityAuthClientE2ETests|FullyQualifiedName~UnityAuthSessionE2ETests)'
./server-cpp/tools/run-e2e.ps1 -AuthExe /build/auth/auth/seamless-auth -Filter 'Hosting!=ManagedArtifact'
```

| 実行範囲 | 成功 | 失敗 | スキップ | 終了コード | テスト所要時間 | コンテナ内 TRX |
| --- | ---: | ---: | ---: | ---: | --- | --- |
| Auth 関連4クラス | 36 | 0 | 0 | 0 | 6分24秒 | `/build/e2e/results/_bc79a83ee911_2026-11-22_14_12_51_net10.0.trx` |
| 全体、`Hosting!=ManagedArtifact` | 80 | 0 | 3 | 0 | 13分52秒 | `/build/e2e/results/_34a67aaa8999_2026-11-22_14_19_25_net10.0.trx` |

全 C# 版の基準 TRX（`_06dab1cfc7eb_2026-11-22_13_44_30_net10.0.trx`）は81成功・0失敗・3スキップ。その成功81件のうち、Gateway の公開 DLL を検査する `GatewayRemoteArtifactClosureE2ETests.ReleaseRemoteGateway_HasNoLegacyDatabaseAssemblyOrTypeReference` は `Hosting=ManagedArtifact` のため今回の指定フィルタで除外された。この1件を除いて、全83件のテスト名と結果は基準と一致した。絞り込みの36件も基準の同対象と一致した。

スキップは基準と同じ3件。Windows の TCP リスナー所有者を使う `PortOwnershipE2ETests` の2件と、`SEAMLESS_ADMIN_SERVER_ARTIFACT` が未指定の `AdminUnityArtifactTests` の1件だった。失敗はなく、差し替えのためのコード修正や再試行は不要だった。

## 独立レビュー後の Auth 修正（common 修正前）

- 指摘4のユーザー名キーは、既存のトリムと invariant lowercase の結果を SHA-256 で固定長化した。非空キーは接頭辞込み37バイトで、空白のみの入力は従来どおりユーザー名別のキーを作らない。ログイン入力に新しい形式制約は加えておらず、分類、ロック閾値、ステータスと文言を変える入力は確認していない。開発コンテナの .NET 10 で全 Unicode スカラーの lowercase 変換を列挙し、C++ の既存表と変換1432件が一致した。
- 指摘5の未知ユーザーには、salt 16バイト、PBKDF2-SHA256 10万回、出力32バイトでダミー照合を行う。未知ユーザーの返信は従来の `Invalid username or password.`。ダミー分は PBKDF2 ヒストグラムに計上する。既存ユーザーでは SQLite 行に記録された反復数を使用するため、すべてのアカウントの応答時間が一致することは測定していない。
- ログイン窓のちょうど境界と1 tick 後、別 TCP 接続からの NOCASE 同時登録、別プロセスの SQLite 排他ロック中の書き込み待機と解放後の保存、およびダミー照合の回帰試験を追加した。

```powershell
./server-cpp/tools/dev.ps1 bash -lc 'cmake -S server-cpp -B /build/auth -G Ninja -DSEAMLESS_ONLY_MODULES="common;auth" && cmake --build /build/auth --target seamless-auth seamless_auth_tests -j 2 && ctest --test-dir /build/auth/auth --output-on-failure'
# 100% tests passed, 0 tests failed out of 16
./server-cpp/tools/dev.ps1 bash server-cpp/auth/tests/compare/run.sh
# PASS 55 reference comparisons and both interoperability directions
```

既存の比較55項目と SQLite・v3 の双方向互換は終了コード0で通った。受信境界の試験を比較ドライバに追加した後の実行は、既存55項目と双方向互換を再度通過し、新規境界試験で終了コード1になった。C# 参照版は binary・text とも、5バイトのフレームヘッダーを除いた protobuf が4194304バイトなら受理し、4194305バイトで HTTP 200、gRPC status 8（`Received message exceeds the maximum configured message size.`）を返した。修正前の common をリンクした C++ は binary の4194304バイトを受理し、4194305バイトで HTTP 413 を返した。この実行の C++ text 境界は binary 側の失敗により未到達。

**common の修正待ち。** Auth の `handler_workers` / `handler_queue_limit` と `health_workers` / `health_queue_limit` を設定してヘルス経路を分離し、ログイン負荷でヘルスチェックがふさがらないことを試験する。gRPC の復号後受信上限を4194304バイトに合わせ、binary・text の境界を再検証する。両変更の統合後に単体、比較、`-ArtifactsName e2e-auth` を使う Auth 差し替え E2E を実行する。今回の修正後の E2E は未実施。

## 独立レビュー後の Auth 修正（common 統合）

ASP.NET Core はアプリコードを .NET の共有スレッドプールで実行する。C++ 版ではソケット処理を従来どおり4スレッドで実行し、同期 SQLite・PBKDF2 を通常処理4スレッドに分離した。現行配備の CPU 上限500mで並行する計算数を限定し、最大16,777,240バイトの本体を持てる通常要求の待機を4件（実行枠1回分、要求本体だけで最大約64 MiB）に制限した。これは待機要求の本体の見積もりであり、プロセス全体のメモリ上限は k8s の256 MiB。通常枠が埋まった際の HTTP 503 は C++ 版の過負荷制御。**2026-11-23 変更:** 待機4件の制限では同時9本以上のログインが 503 になった（C# 版は同時32本で全件成功）。待機の上限を件数ではなく本体の合計バイト数で持つように改め（`handler_queue_bytes_limit` = 4 × 16,777,240 バイトで、要求本体の見積もりは従来と同じ約64 MiB）、件数は1,024件まで待てるようにした。本体の小さい通常のログイン・登録は待ち行列に並び、最大サイズの本体だけが従来どおり4件で頭打ちになる。ヘルス用は2スレッド・16件待機とし、`/healthz`、`/readyz`、`/metrics` を割り当てた。この2スレッドで SQLite を読む readiness または metrics と、もう一方のプローブを並行して実行できる。 [ASP.NET Core のスレッドプール](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/best-practices?view=aspnetcore-10.0#avoid-blocking-calls)

| 指摘 | Auth の対応と根拠 |
| --- | --- |
| 1. 接続期限・ヘッダー上限 | common の既定値を使用。TLS 10秒、要求ヘッダー30秒、keep-alive 130秒、本文と返信の最低速度240 B/s（猶予5秒）、要求行8192バイト、ヘッダー合計32768バイト・100件。期限と414/431の回帰試験は common 側。 |
| 2. 停止 | SIGTERM／SIGINT で `stop()` を呼び、common の30秒のネットワーク停止期限を適用。その後 `wait_for_handlers()` で実行中の同期コールバックを待ち、ストアとメトリクスを破棄する。SQLite の busy 待ち中など、同期処理の完了までプロセスは残り得る。 |
| 3. 同期ハンドラーによる I/O 占有 | 通常処理とヘルスを分離。別プロセスの SQLite 書き込みロックでログイン4件が UPDATE 待ちに達した状態を作り、各ヘルス経路が1秒以内に HTTP 200 と期待する本文を返し、ロック解除後に4件とも成功することを単体試験で確認した。SQLite 読み取り自体が止まる障害では `/readyz` と `/metrics` も影響を受ける。 |
| 4. 失敗キーの保持サイズ | 従来の正規化を使い、ユーザー名別キーを SHA-256 で37バイトに固定。ログイン窓の境界、空白を含む正規化、長い入力、閾値と返信を回帰試験で確認。 |
| 5. 存在しないユーザーの照合 | 固定パラメーターの PBKDF2 10万回を実行。未知ユーザーへの返信と PBKDF2 メトリクスを単体で確認。保存済みユーザーの反復数は行ごとの値を使い、反復数が異なる行との応答時間差は残る。 |
| 8. gRPC-Web 本文の上限 | Auth の3 RPC とも common に復号後4,194,304バイトの上限を指定。gRPC 経路の HTTP 上限16,777,240バイトは分割 base64 を含めて確保し、その他の HTTP 経路は common の既定1 MiBを採用。比較ドライバで binary・text とも両版が4,194,304バイトを受理し、4,194,305バイトに HTTP 200・gRPC status 8・同じメッセージを返すことを確認した。 |

指摘6・7・9は ZoneManager 固有。Auth で追加済みの競合試験は、別 TCP 接続からの同時登録、別プロセスによる SQLite 排他ロック、ログイン窓のちょうど境界とその1 tick 後を対象とする。

### 検証結果

C++ ターゲットは警告なしでビルド完了。CTest は Auth 17件と common 36件がすべて成功。追加したヘルス分離試験は20回連続で成功した。

```powershell
./server-cpp/tools/dev.ps1 bash -lc 'cmake -S server-cpp -B /build/auth -G Ninja -DSEAMLESS_ONLY_MODULES="common;auth" && cmake --build /build/auth --target seamless-auth seamless_auth_tests seamless_common_tests -j 2 && ctest --test-dir /build/auth --output-on-failure'
# [47/47] Linking CXX executable auth/seamless_auth_tests
# 100% tests passed, 0 tests failed out of 53
# Total Test time (real) = 4.54 sec
./server-cpp/tools/dev.ps1 bash -lc 'ctest --test-dir /build/auth/auth -R HealthRoutesRespondWhileEveryLoginHandlerWaitsToWrite --repeat until-fail:20 --output-on-failure | tail -n 7'
# 100% tests passed, 0 tests failed out of 1
```

C# 比較は既存55項目と、追加の受信境界8ケース（2実装 × binary・text × 上限内外）が成功。SQLite ファイルを相互に開いてログインし、相手が発行した v3 トークンを両方向で検証した。PEM／PKCS#12 の TLS、検証対象名、稼働中サーバーへの SIGINT／SIGTERM も確認した。以下は終了コード0。

```powershell
./server-cpp/tools/dev.ps1 bash server-cpp/auth/tests/compare/run.sh
# PASS C# DB → C++ login and peer-issued token validation
# PASS C++ DB → C# login and peer-issued token validation
# PASS 55 reference comparisons and both interoperability directions
# PASS protobuf receive boundary in C# and C++ (binary and text)
./server-cpp/tools/dev.ps1 bash server-cpp/auth/tests/runtime.sh
# PASS PEM TLS, hostname validation, INT shutdown (exit 0)
# PASS PKCS12 TLS, hostname validation, TERM shutdown (exit 0)
```

### Auth 差し替え E2E

実行コンテナのプロセス一覧でも `seamless-auth`、`GatewayServer.dll`、`ZoneManagerServer.dll`、`ProgressServer.dll` を確認した。比較時の基準は同じフィルターの80成功・3スキップ・失敗0。今回の全体実行は76成功・3スキップ・4失敗で終了コード1。基準と実行対象83件が一致し、結果の差は下表の4件。以前に絞り込んだ認証関連4クラスは36件すべて成功した。基準の実行時間13分52秒に対して今回は36分37秒。実行時間の差の原因は特定していない。

```powershell
./server-cpp/tools/run-e2e.ps1 -AuthExe /build/auth/auth/seamless-auth -ArtifactsName e2e-auth -Filter 'Hosting!=ManagedArtifact'
# Results File: /build/e2e-auth/results/_a1d6f5d1277a_2026-11-22_15_41_45_net10.0.trx
# Failed!  - Failed:     4, Passed:    76, Skipped:     3, Total:    83, Duration: 36 m 37 s
```

失敗した4件は同じビルド済み E2E アセンブリを使って絞り込み実行した。全 C# では3件、Auth 差し替えでは4件が失敗した。全体実行と切り分け実行はそれぞれの結果ディレクトリに保存した。

```powershell
$filter = '/TestCaseFilter:(FullyQualifiedName~Phase6FailureE2ETests|FullyQualifiedName~GhostUpdateAndRemoveCrossGatewaysWhenEachZoneIsLocalToOnlyOneGateway|FullyQualifiedName~AdminTopologyTransferE2ETests)'
./server-cpp/tools/dev.ps1 --docker-socket bash -lc 'unset SEAMLESS_E2E_AUTH_EXE SEAMLESS_E2E_ZONEMANAGER_EXE SEAMLESS_E2E_PROGRESS_EXE SEAMLESS_E2E_GATEWAY_EXE; dotnet vstest /build/e2e-auth/bin/E2ETests/release/Seamless.E2ETests.dll /ResultsDirectory:/build/e2e-auth/focus-csharp /Logger:trx "$1"' e2e-auth-focus $filter
# Results File: /build/e2e-auth/focus-csharp/_3bfbe84cf166_2026-11-22_16_13_52_net10.0.trx
# Failed!  - Failed:     3, Passed:     1, Skipped:     0, Total:     4, Duration: 4 m 38 s
./server-cpp/tools/dev.ps1 --docker-socket bash -lc 'export SEAMLESS_E2E_AUTH_EXE=/build/auth/auth/seamless-auth; unset SEAMLESS_E2E_ZONEMANAGER_EXE SEAMLESS_E2E_PROGRESS_EXE SEAMLESS_E2E_GATEWAY_EXE; dotnet vstest /build/e2e-auth/bin/E2ETests/release/Seamless.E2ETests.dll /ResultsDirectory:/build/e2e-auth/focus-native /Logger:trx "$1"' e2e-auth-focus $filter
# Results File: /build/e2e-auth/focus-native/_5f033bbec07e_2026-11-22_16_19_35_net10.0.trx
# Failed!  - Failed:     4, Passed:     0, Skipped:     0, Total:     4, Duration: 5 m 29 s
```

| 失敗した試験 | C++ Auth の E2E 全体 | C++ Auth の絞り込み | 全 C# の絞り込み |
| --- | --- | --- | --- |
| `Phase6FailureE2ETests.RestartedZoneManagerRetainsSharedRegistryAndGhostTopologyContinuity` | 68行目。登録、ログイン、両ゾーンへの参加の後、ZoneManager 再起動前の初回ゴースト配送がタイムアウト。 | 68行目で再現。 | 成功。 |
| `Phase6FailureE2ETests.RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart` | 26行目。Redis 停止前の初回ゴースト配送がタイムアウト。 | 26行目で再現。 | 57行目。Redis 復旧後のゴースト配送がタイムアウト。 |
| `MultiGatewayE2ETests.GhostUpdateAndRemoveCrossGatewaysWhenEachZoneIsLocalToOnlyOneGateway` | 116行目。クロス Gateway のゴースト配送がタイムアウト。 | 116行目で再現。 | 116行目で再現。 |
| `AdminTopologyTransferE2ETests.AuthorizedAdminDiscoversAndTransfersToUnconnectedRuntimeTopologyZone` | 21行目。登録成功後、Gateway が初回のゾーン参加を拒否。 | 23行目。初回参加は成功したが、転送先が登録済みだった。 | 同じ23行目で再現。 |

`RestartedZoneManagerRetainsSharedRegistryAndGhostTopologyContinuity` を `/TestCaseFilter:FullyQualifiedName~RestartedZoneManagerRetainsSharedRegistryAndGhostTopologyContinuity` で単独実行すると、同じ E2E アセンブリで全 C# と C++ Auth がそれぞれ1件成功した。

- 全 C#（34秒） `/build/e2e-auth/restart-csharp/_d406c6b02dec_2026-11-22_16_25_43_net10.0.trx`
- C++ Auth（28秒） `/build/e2e-auth/restart-native/_9b69e36df0d2_2026-11-22_16_26_31_net10.0.trx`

残るゴースト配送2件も C++ Auth で1件ずつ VSTest を起動して実行し、両方成功した。実行中に開発コンテナで `free -h` を確認した時点の利用可能メモリは16 GiBだった。

- `RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart`（34秒） `/build/e2e-auth/RedisOutageFailsClosedForGhostDeliveryAndRecoversAfterOwnedContainerRestart-native/_f855f93c5e13_2026-11-22_16_27_24_net10.0.trx`
- `GhostUpdateAndRemoveCrossGatewaysWhenEachZoneIsLocalToOnlyOneGateway`（32秒） `/build/e2e-auth/GhostUpdateAndRemoveCrossGatewaysWhenEachZoneIsLocalToOnlyOneGateway-native/_f855f93c5e13_2026-11-22_16_27_59_net10.0.trx`

`AdminTopologyTransferE2ETests` も同じ C++ Auth で単独実行して1件成功した（24秒、`/build/e2e-auth/admin-native/_711a8ffea2fa_2026-11-22_16_28_40_net10.0.trx`）。開始前の `free -h` は利用可能15 GiB。単独実行には上の VSTest コマンドの `/TestCaseFilter` を1件に変更して使用した。

失敗4件は単独にすると C++ Auth で全件成功し、クロス Gateway の配送と管理トポロジーのアサーションは全 C# でも同じ箇所で再現した。メモリ逼迫の連絡を受け、全体試験は指定の1回で終えた。負荷と各失敗の因果は特定できておらず、全体の80成功・失敗0は未達。切り分けのための実装変更は行っていない。
