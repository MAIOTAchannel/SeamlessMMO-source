# ProgressServer の trade 移植・検証記録

## 経路と実装

| 経路 | 結果 |
|---|---|
| POST /api/progress/session | 実装済み・比較一致。Canonical の認証、入力、正規セッション案内、IsolatedProof の初回登録、再送、新セッションによる世代更新、旧セッションの失効を確認。 |
| POST /api/progress/command | 実装済み・比較一致。11操作、保存結果の照会、両当事者のロック、オファー、決済、取り消し、期限切れ、所持品・残高・台帳・通知を確認。 |

C# の TradeService に独自の監査イベント出力はない。C++ は登録と変更の DB 障害をそれぞれ session_registration と trade_command で記録する。比較基盤は主要メトリクスの公開と SIGTERM 正常終了を検査する。各クエリの実測処理時間やメトリクスの全サンプルの一致は比較対象外。

土台の追加は Pool::ensure_current_generation、テキスト引数の埋め込み NUL の処理、GUID の N/D/B/P/X 解析・正規化、共有の Catalogs::item_catalog、DTO 本文用 read_json_body、比較基盤の分離設定・生成値の対応表・SQL fixture・実装切り替え・ロック保持・case 別環境設定。typed_field は normal 担当による追加を使用。GetInt64 の整数列と scalar long の型条件の違いを progress/README.md に記載。normal_kill.cpp の一部の読み取りに型検査がなかったことを coordinator に連絡済み。

## 実行したコマンド

コマンドはリポジトリのルートで実行する。ビルド・単体は Linux 開発コンテナ内。run.py はホストから試験専用の PostgreSQL 16 を起動する。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/progress-trade -G Ninja '-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress'
./server-cpp/tools/dev.ps1 cmake --build /build/progress-trade --target seamless-progress seamless_progress_tests -j2
./server-cpp/tools/dev.ps1 ctest --test-dir /build/progress-trade -R '^Progress' --output-on-failure
$env:PROGRESS_COMPARE_CPP_BUILD='/build/progress-trade'
$env:PROGRESS_COMPARE_REF_BUILD='/build/progress-trade-ref'
$env:PROGRESS_COMPARE_PREBUILT='1'
$env:PROGRESS_COMPARE_GENERATED_COLUMNS='generated-columns.json'
python -B -u server-cpp/progress/tests/compare/run.py trade-open trade-settlement
python -B -u server-cpp/progress/tests/compare/run.py trade-switch-ref trade-open trade-switch-cpp trade-settlement
python -B -u server-cpp/progress/tests/compare/run.py trade-open trade-switch-ref trade-settlement
```

残高 93/107、所持数 3/7、台帳6行、trade_result 1行を SQL で検査。最終承諾と相手の再送を8件同時に送り、決済後にも32件を再送した。参加者スナップショット変更の Busy は C# の契約どおり、その本文とステータスが完全に一致した場合だけ1回再送した。新しい宛先スタックへの分配では、その UUID と台帳の destination_stack_id の結合、両者の合計所持数15を検査。注文の取り消しと承諾が競合する2つの順序、参加者を共有する新規作成との競合、無関係な取引がロック中も進むことを別々の DB で検査。台帳エラー後に片側の資産変更や最終コマンドが残らないことも確認。

C# の GUID、入力ハッシュ、オファーハッシュの実測を GTest に固定。missing catalog と必須メタデータ欠落に対し、双方の起動終了コードは 134。標準エラーの診断文は実装ごとに異なる。指紋の GTest は配布カタログの C# 固定値と照合する。

以下の表は、このディレクトリ内の各実行ログから数えた MATCH 行（HTTP と SQL fixture）と最終出力。HTTP ではステータス、未正規化部分の本文、主要ヘッダーを比較する。生成値のある表は参照整合性と写像後の全行を比較し、共通 exclusions.json の移行時刻3列には既存の除外を適用する。Proof は26表、Canonical は43表。

| ログ名 | MATCH | 出力末尾 |
|---|---:|---|
| regression.log | 48 | Compared 43 tables |
| settlement.log | 70 | Compared 43 tables |
| ref-to-cpp.log | 70 | Compared 43 tables |
| cpp-to-ref.log | 70 | Compared 43 tables |
| proof.log | 7 | Compared 26 tables |
| capacity.log | 16 | Compared 43 tables |
| cutover.log | 13 | Compared 43 tables |
| cancel.log | 14 | Compared 43 tables |
| expiry.log | 11 | Compared 43 tables |
| rollback.log | 20 | Compared 43 tables |
| results.log | 24 | Compared 43 tables |
| offer.log | 27 | Compared 43 tables |
| corruption.log | 34 | Compared 43 tables |
| unrelated-lock.log | 11 | Compared 43 tables |
| catalog-failure.log | 9 | Compared 43 tables |
| race-accept-first.log | 18 | Compared 43 tables |
| race-cancel-first.log | 18 | Compared 43 tables |
| race-create.log | 19 | Compared 43 tables |
| new-stack.log | 32 | Compared 43 tables |
| scalar-type.log | 8 | Compared 43 tables |
| media-verify.log | 42 | Compared 26 tables |
| reward-opt-in.log | 3 | Compared 26 tables |

## 最終反映後の再検証

整数型の修正は /build/progress-trade/work/server-cpp の写しで検証し、4ファイルの SHA-256 が写しの元と一致することを確認して反映した。写しの Progress GTest は20/20。共有ツリーからの最終リンクと単体の末尾は以下のとおり（/build/progress-trade/final-link.log、final-unit.log）。

```text
[62/64] Linking CXX executable progress/seamless-progress
[64/64] Linking CXX executable progress/seamless_progress_tests
100% tests passed, 0 tests failed out of 20
```

次の実行は他の試験・ビルドと重ねず、コンテナ内 free -h の available 15 GiB を確認して開始した。invalidations は normal-envelope の対象10要求、wallet-and-reader-in-open-trade は trade-scalar-type の既存プレイヤーを使う部分。比較基盤はこれらを各側の DB に適用した。trade-media は42件。IsolatedProof で正常に新規報酬が一度だけ記録されることも別途 reward-opt-in.log の SQL で確認した。

```powershell
$out=Join-Path $env:TEMP 'orca-progress-trade-605a8bd1'
$env:PROGRESS_COMPARE_REF_DB_NAME='progress-compare-trade-final-ref'
$env:PROGRESS_COMPARE_CPP_DB_NAME='progress-compare-trade-final-cpp'
python -B -u server-cpp/progress/tests/compare/run.py foundation "$out/invalidations" trade-media trade-envelope trade-session trade-handoff trade-switch-ref trade-open trade-switch-cpp "$out/wallet-and-reader-in-open-trade" trade-held-fixture trade-settlement
```

終了コード0、MATCH 173行、両側それぞれ1件の Busy 再送。同じ取引で C# が作成した行を C++ が読み書きした。最終ログ final-comparison.log の抜粋は次のとおり。

```text
MATCH GetInt64 reads int2 session epoch 200
MATCH fixture update peer while actor waits ('ok', 'UPDATE 1\n1\n')
MATCH fixture verify both transactions committed and restore balances ('ok', '1\nUPDATE 2\n')
MATCH fixture verify balances inventory and ledger ('ok', 'DO\n')
SIGTERM exit 0
SIGTERM exit 0
Compared 43 tables
```

両 DB の実際のロック待ちを pg_blocking_pids で確認したあと、別接続で相手の残高を更新し、保持側も COMMIT して、終了時に両方の更新が残ることを検査した。最終比較用コンテナ名が docker ps -a から消えたことを確認済み。

ASan + UBSan は SEAMLESS_SANITIZE:BOOL=ON の Debug 構成で -fsanitize=address,undefined を確認。共有ツリーでのコマンドと末尾。

```powershell
./server-cpp/tools/dev.ps1 cmake --build /build/progress-trade/san --target seamless_progress_tests -j2
./server-cpp/tools/dev.ps1 ctest --test-dir /build/progress-trade/san -R '^Progress' --output-on-failure
```

```text
20/20 Test #23: ProgressLifecycleRecovery.ConfirmedClaimAuthorityMatchesReference ... Passed
100% tests passed, 0 tests failed out of 20
Total Test time (real) = 1.35 sec
```

## DTO 共通化への引継ぎ

要求列は server-cpp/progress/tests/compare/cases/trade-dto.json。C# のステータス・本文・主要ヘッダーと C++ の差は本報告と同じフォルダの dto-before.log に保存した。実行は前記の Canonical 比較設定で python -B -u server-cpp/progress/tests/compare/run.py trade-dto。要求19件のうち12件一致、7件差分、実行後の43表は一致。差は session の先行 UserId 不正・エスケープ表記の重複 SessionId と、command の先行 SessionEpoch、Command、Operation、Lines 内の Quantity、ProtocolVersion の不正にある。C# は7件とも空本文の HTTP 400 を返す。文字列 "+2" と "+02" は C#・C++ の双方が受理した。両経路を共通 DTO 部品へ切り替え、同じ19件を再比較する作業は次の依頼で扱う。
