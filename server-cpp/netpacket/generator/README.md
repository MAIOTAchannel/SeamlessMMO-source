# パケット定義の再生成

リポジトリルートで以下を実行します。生成器は SDK 10 を使用し、C++ ビルドには SDK が不要です。

```powershell
./server-cpp/tools/dev.ps1 dotnet build server-cpp/netpacket/generator/Generate/Generate.csproj --artifacts-path /build/netpacket-gen
./server-cpp/tools/dev.ps1 dotnet /build/netpacket-gen/bin/Generate/debug/Generate.dll /src /build/netpacket-gen
```

更新対象は `generated/packets.hpp`、`generated/packet_catalog.inc`、`tests/vectors/packets.json` です。生成器はファイル別の定義数を標準出力に表示します。

Unity 共通・クライアント、Unity ZoneServer、Gateway、LoadTest の定義は別々の .NET アセンブリに `Compile Include` でリンクします。具象クラスで名前が `Packet` で終わるものか、実使用コードの `SubscribeReusable`、`Subscribe`、`SubscribeControl`、`Send`、`Write`、`WriteNetSerializable`、`SubscribeNetSerializable`、`SubscribeNetSerializableReusable` の第1型引数に名前が現れるものを候補にします。型引数の検索は Roslyn による構文検索です。コンパイル済みの型から `NetSerializer.RegisterInternal<T>` と同じ BindingFlags、公開アクセス条件、`IgnoreDataMember` 条件でプロパティを得ます。

完全修飾名が同じ定義は各アセンブリでプロパティの順序・名前・型を比較し、差異があれば出力前に失敗します。名前空間が異なる型は C++ でも別の名前空間を持ちます。各型のハッシュに基づく固定シードで入力を用意し、vendored LiteNetLib の `NetPacketProcessor.Write` を呼び出します。各型につき非空と空の文字列・コレクションを含む2ケースを出力します。
