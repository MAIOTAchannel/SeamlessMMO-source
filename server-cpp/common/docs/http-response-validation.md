# Gateway Progress 用の HTTP 応答読み取り

- `HttpCall.skip_non_success_body` は既定 false。true では非 2xx のステータスとヘッダを受け取った時点で、空の本文とエラーなしの結果を返し、ソケットを閉じる。
- `HttpResult.declared_content_length` は有効な応答の `Content-Length` の値。body_limit エラーでも `response` にステータスとヘッダが残り、本文は空。Gateway は `error == http::error::body_limit` のとき、この値が `HttpCall.body_limit` を上回れば `ContentLengthTooLarge`、それ以外を `BodyTooLarge` と分類できる。
- Gateway 向け設定では chunked の実データを数える。チャンク長だけが到着している間は上限超過にせず、超過を確認した時点で終端チャンクを待たず返す。固定長の応答では HTTP のメッセージ境界で読了する。
- gRPC-Web は専用呼び出しでこの設定を無効にし、body_limit は従来と同じトランスポートエラーとして扱う。

.NET 10 の `ResponseHeadersRead` プローブは `/build/common-ref/headers-ed35/Headers.csproj`。Gateway と同じ順序でステータス、宣言長、実データ量を判定した。HTTP 503 と宣言超過の相手はヘッダだけを送り接続を保持した。chunked の相手はチャンク長を送った後、本文の送信を保留して結果が未完了であることを確認し、終端チャンクなしで本文を送信した。

```text
HttpStatus: status=503 length=1048577 bytesRead=0 X-Probe=header
ContentLengthTooLarge: status=200 length=1048577 bytesRead=0 X-Probe=header
BodyTooLarge: status=200 length=none bytesRead=1048577 X-Probe=header
```

継続の理由は HTTP 共通実装の局所変更で、委任なしの指定があるため。

隔離コピーで `--parallel 2` のビルドを行い、通常の common テスト 40 件が通過した。

```text
[29/29] Linking CXX executable common/seamless_common_tests
100% tests passed, 0 tests failed out of 40
Total Test time (real) =   3.34 sec
```

共有ツリーへ 2026-11-23 01:51:15 JST に反映し、01:53:38 JST に `--parallel 2` の警告なしビルドとテストを確認した。変更した4ファイルのハッシュが隔離コピーと一致することも確認した。この追加修正では通常構成の common を実行した。

```text
[31/31] Linking CXX executable common/seamless_common_interop
100% tests passed, 0 tests failed out of 40
Total Test time (real) =   3.25 sec
```
