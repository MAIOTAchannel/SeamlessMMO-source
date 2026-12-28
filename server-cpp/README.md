# server-cpp

既存サーバー（.NET の `backend/gateway/*` と Unity の ZoneServer）を C++ で作り直したもの。
クライアント（Unity、C#）は変更しない。そのため、プロセスの外から見える形式はすべて既存と一致させる。

- UDP: LiteNetLib 2.1.4（`third_party/Seamless.LiteNetLib.Bounded`）の通信形式と、その上のパケット
- gRPC-Web（HTTP/1.1、単発呼び出しのみ）と `backend/Protos/*.proto`
- HTTP の JSON API、`/metrics`、ヘルスチェックのパスと応答
- Redis のキー名・Lua スクリプト・Stream、PostgreSQL のスキーマ・ロックキー、SQLite のスキーマ
- 環境変数名、起動引数、終了コード（設定エラーは 78）、標準出力のログ形式

既存の C# 実装が仕様の正本である。挙動に迷ったら C# のソースを読み、同じ結果になるようにする。
切り替えは全サービスがそろってから一括で行う。それまで既存のコードは変更しない。

## モジュール

| ディレクトリ | 内容 | 元になる C# |
| --- | --- | --- |
| `common/` | 設定、ログ、暗号、認証トークン、HTTP、gRPC-Web、メトリクス、停止シグナル | `backend/Shared` ほか |
| `lnl/` | LiteNetLib 互換の UDP 層 | `third_party/Seamless.LiteNetLib.Bounded/LiteNetLib` |
| `netpacket/` | NetDataWriter/Reader、ハッシュによる振り分け、生成済みパケット定義 | `LiteNetLib/Utils`、各 `*Packets.cs` |
| `auth/` | AuthServer | `backend/gateway/AuthServer` |
| `zonemanager/` | ZoneManagerServer | `backend/gateway/ZoneManagerServer` |
| `progress/` | ProgressServer | `backend/gateway/ProgressServer` |
| `gateway/` | GatewayServer | `backend/gateway/GatewayServer` |
| `zone/` | ZoneServer | `unity/Assets/_Server`、`unity/Assets/_Shared` |

## ビルドとテスト

ビルドは Linux の開発用コンテナの中で行う（本番も Linux）。ホストに必要なのは Docker だけ。

```powershell
./server-cpp/tools/dev.ps1 --build-image
./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/all -G Ninja
./server-cpp/tools/dev.ps1 cmake --build /build/all
./server-cpp/tools/dev.ps1 ctest --test-dir /build/all --output-on-failure
```

ビルド出力は名前付きボリュームの `/build` に置く。並行して作業するときは `/build/<作業名>` のように分ける。

## 規約

- C++20。コンパイラは g++ 14。警告は `seamless_warnings` を PRIVATE でリンクして有効にし、警告を残さない。
- 依存ライブラリは開発用イメージ（`docker/dev.Dockerfile`）に apt で入っているものだけを使う。
  Boost（Asio、Beast、JSON、URL）、protobuf、libpq、hiredis、sqlite3、OpenSSL、GoogleTest。
  追加が必要なら Dockerfile を勝手に変えず、理由を添えて報告する。
- gRPC ライブラリは使わない。gRPC-Web は `common/` の実装を使う。
- 名前空間は `seamless::<モジュール名>`。ファイル名は `snake_case.hpp` / `.cpp`、型は `PascalCase`、関数と変数は `snake_case`。
- 各モジュールの構成は `include/seamless/<モジュール名>/*.hpp`、`src/*.cpp`、`tests/*_test.cpp`、`CMakeLists.txt`。
  ライブラリのターゲット名は `seamless_<モジュール名>`、実行ファイル名は `seamless-<サービス名>`（例: `seamless-auth`）。
- 他のモジュールのディレクトリは編集しない。必要な変更があれば報告する。
- エラーは例外ではなく戻り値（`std::expected` か `std::optional`）で返すのを基本とする。
  例外を使うのは、起動時の設定エラーなど回復しない場面だけ。
- バイト列の解釈では、長さの確認をしてから読む。外部から来たデータで範囲外を読まない。
- 秘密情報（パスワード、トークン、共有秘密、接続文字列）をログに出さない。
- 時刻と乱数は差し替えられる形で受け取り、単体テストで固定できるようにする。
- コメントは、コードから読み取れない理由や、C# 実装との対応（`ファイル:行`）を書く。
- 単体テストは GoogleTest。C# の単体テストのうち、通信形式・符号化・状態遷移など壊れやすい部分を選んで移す。
  期待値は、可能なら C# 実装を実際に動かして得た値を使う。

## 受け入れの基準

既存の C# の E2E（`backend/gateway/E2ETests`）を、起動対象だけ C++ の実行ファイルに差し替えて通す。
E2E のテストコードは C# の LiteNetLib とパケット定義をそのまま使うので、通信形式が合っているかの検証器になる。
