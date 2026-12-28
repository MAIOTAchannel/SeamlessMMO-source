# Progress 共通 DTO バインド

## 公開 API と各群の切り替え

公開ヘッダーは `<seamless/progress/json.hpp>`。

- 通常の ASP.NET DTO 経路は `read_json_body` → `parse_dto_json` → `bind_dto_object` の順に使う。入力の UTF-8 バッファはバインド終了まで保持する。visitor は `dto_name` と宣言型の変換関数で各出現を検証する。構文・バインド失敗は空本文の HTTP 400 を返し、成功時の DTO を既存のアプリ検証に渡す。
- 型変換は `dto_int32`、`dto_int64`、`dto_uint64`、`dto_bool`、`dto_string`、`dto_guid`、`dto_enum`、`dto_date_time`。入れ子は `bind_dto_object` に再帰し、同じプロパティの各出現で DTO の初期値から構築する。`dto_nullable` と `dto_array` が値や要素の変換を呼ぶ。
- normal と lifecycle は `normal_dto.hpp` 等の入口を `DtoValue` の visitor に切り替え、既存処理に渡す DTO や `boost::json::object` を生成する。trade はバインド済みの値を既存の入力検証とハッシュ生成へ渡す。guild / friends は C# のフィールド型に沿って visitor を定義する。文字列 DTO は `dto_string` で読み、`InputRules` や `int.Parse` に対応する業務検証をバインド後に行う。
- lifecycle の current-consumer は個別の本文取得を維持し、`dto_exact_properties` で同一階層の名前・重複を検査する。C# の `GetRawText` に対応する `dto_valid_raw_utf8` を使い、名前または本文の UTF-8 復号エラーを空本文の HTTP 500 にする。厳密バインドでは `dto_name(..., false)` と整数変換の `allow_quoted=false` を選び、通常の入力エラーは経路固有の応答にする。
- placements の prepare、activate、close、switch、prepared/cancel、orphan/close は切り替え済み。移行手順は `server-cpp/progress/README.md` に記載した。

## C# 実測の規則

- .NET 10 の Kestrel minimal API を `Program.cs` と同じ `PropertyNamingPolicy=null` で実行した。通常の DTO 145件の内訳は 200 が69件、空本文の400が76件。厳密なキー検査とアプリ側デシリアライズの14件は200が10件、空本文の500が4件。再現用 C# と要求・応答ベクタは `server-cpp/progress/tests/binding-probe/` にある。
- 通常の DTO は宣言名を OrdinalIgnoreCase で照合し、エスケープされた名前も解釈する。同名・大小文字別名が重複した場合は各出現を検証し、すべて有効なら最後の値を使う。入れ子は後のオブジェクトに置き換わる。未知の値は、構文を検査して型変換を省く。
- 符号付き整数の引用文字列は先頭の符号・複数の先頭ゼロを受理する。符号なし整数の引用文字列は符号を拒む。いずれも小数・指数・前後の空白・範囲外を拒む。引用されていない数の先頭の `+` や複数の先頭ゼロは構文エラー。文字列 DTO の `"+2"` と空白を含む文字列はそのまま残る。bool は真偽リテラルを受理し、null は nullable な値や参照型の規則に従う。配列は要素型を検証する。enum は基底整数型の範囲を使い、未定義数値を受理し、文字列入力を拒む。
- GUID は D 形式を読み、英字を小文字にそろえる。DateTime / DateTimeOffset は日付のみ、時間、UTC、数値オフセットを判定し、1〜9999年、UTC 換算範囲、オフセット上限、端数16桁以内を照合した。端数は7桁の100 ns精度に切り詰める。
- コメント、末尾カンマ、本文末尾の別の JSON、深さ65を拒む。通常の DTO の既知の文字列では不正 UTF-8 と単独サロゲートが400になる。未知の値を読み飛ばす場合は受理され得る。不正 UTF-8 を含む名前は未知として読み飛ばし、単独サロゲートを含む名前は400になる。厳密経路では同名キーや余分なキーをアプリ側の入力エラーとして扱い、名前または `GetRawText` の復号例外を500として扱う。

## 実行証跡
参照ベクタは開発用コンテナの `dotnet run --project /binding-work/overlay/tests/binding-probe/BindingProbe.csproj --artifacts-path /build/progress-binding-ref -- /binding-work/overlay/tests/binding-probe/vectors.json` で採取した。環境は `TZ=UTC`。

```text
Measured 159 ASP.NET vectors
```

写しは `/build/progress-binding/work/server-cpp` から構成した。`cmake --build /build/progress-binding/work-build --target seamless-progress seamless_progress_tests -j2` でリンクまで通り、`ctest --test-dir /build/progress-binding/work-build -R "^Progress" --output-on-failure -j2` の末尾は次のとおり。

```text
100% tests passed, 0 tests failed out of 21
Total Test time (real) =   0.18 sec
```

共有ツリーでは次のコマンドを開発用コンテナ内で実行した。

```bash
cmake -S server-cpp -B /build/progress-binding -G Ninja -DSEAMLESS_ONLY_MODULES="common;netpacket;gameshared;progress" -DSEAMLESS_BUILD_TESTS=ON
cmake --build /build/progress-binding --target seamless-progress seamless_progress_tests -j2
ctest --test-dir /build/progress-binding -R "^Progress" --output-on-failure -j2
dotnet build backend/gateway/ProgressServer/ProgressServer.csproj --artifacts-path /build/progress-binding-ref -v:q
dotnet build backend/gateway/ProgressSchemaMigration/ProgressSchemaMigration.csproj --artifacts-path /build/progress-binding-ref -v:q
```

```text
[134/134] Linking CXX executable progress/seamless-progress
23/23 Test #26: ProgressDtoBinding.MatchesAspNetReferenceVectors .............................   Passed    0.02 sec
100% tests passed, 0 tests failed out of 23
Total Test time (real) =   0.19 sec
```

C++ コンパイルに警告はなかった。参照 .NET は両プロジェクトがビルド成功し、ProgressServer の既存参照ソースで nullable 関連の95警告が出た。ベクタ比較は200応答の JSON 値と失敗応答の空本文を検証した。

比較基盤はビルド済みのバイナリを使い、以下の設定で1回実行した。既存159要求と新規20要求の応答がすべて一致し、SQL fixture 4件と最終43表も一致した。

```powershell
$env:PROGRESS_COMPARE_CPP_BUILD='/build/progress-binding'
$env:PROGRESS_COMPARE_REF_BUILD='/build/progress-binding-ref'
$env:PROGRESS_COMPARE_REF_DB_NAME='progress-binding-ref-db'
$env:PROGRESS_COMPARE_CPP_DB_NAME='progress-binding-cpp-db'
$env:PROGRESS_COMPARE_MODE='Canonical'
$env:PROGRESS_COMPARE_PREBUILT='1'
python -u server-cpp/progress/tests/compare/run.py placements placements-binding
```

```text
MATCH orphan/close bad first 400
MATCH orphan/close bad string first 400
MATCH orphan/close all valid 200
MATCH close invalid first nested object 400
MATCH switch invalid first nested object 400
SIGTERM exit 0
SIGTERM exit 0
Compared 43 tables
```

試験用コンテナは終了した。日時の参照比較は UTC で実行した。normal、trade、lifecycle、guild、friends の各経路への反映は各群の担当作業。
