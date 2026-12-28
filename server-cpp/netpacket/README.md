# seamless_netpacket

`<packets.hpp>` は `seamless::netpacket::packets` 以下に型を公開します。完全修飾 C# 型名を `type_name`、ワイヤ先頭の64ビットハッシュを `type_hash` で取得できます。フィールドは snake_case です。`Class` は C++ の予約語なので `class_id` に対応します。文字列やコレクションは空、数値はゼロで初期化するため、C# 側の意味上の既定値が必要なら呼び出し側で設定してください。

`NetPacketProcessor::write` はヘッダ付きで出力します。`serialize` と `deserialize` は型が既知のペイロードに対して使います。`subscribe<T>` のハンドラ引数は呼出し中だけ有効です。受信範囲を所有するバッファは Reader の使用中に保持し、Writer が公開するバイト列の view は Writer を更新する前に消費してください。C# が例外で表す異常は、Reader の `false` または Processor の `ReadResult` で通知します。

`read_all_packets` は先行の正常なパケットを配信した後、最初のエラーで停止します。`unknown_hash` では C# と同じく8バイトのハッシュを消費し、Reader は直後の位置に進みます。未知型のペイロード長は判定できないため、上位層で次のパケット境界が分かる場合だけ続行してください。境界が特定できない場合は受信範囲の残りを破棄してください。途中で切れたハッシュや不正なペイロードでは、そのパケットの先頭から読み取り位置を進めません。

直列化対象の文字列は UTF-8 で保持し、長さ制限は .NET と同じ UTF-16 コードユニットで数えます。`Guid` は `Guid.ToByteArray()` 順です。配列と非 null の List は要素数を ushort で書きます。

C# の `PutBytesWithLength` は `byte[]` の実長を ushort に変換し、その長さの接頭辞と、配列先頭から変換後の長さ分のバイトだけを出力します。65,535 バイトは `FF FF` と全データ、65,536 バイトは `00 00` のみ、65,537 バイトは `01 00` と先頭1バイトになります。C++ は65,536バイト以上の `Bytes` に `false` を返します。利用側は `put`、`put_bytes_with_length`、`serialize`、`NetPacketProcessor::write` の戻り値を必ず確認し、失敗したパケットを送信しないでください。各パケットの長さ制限と手書き形式の範囲は [実装報告](report.md) を参照してください。
