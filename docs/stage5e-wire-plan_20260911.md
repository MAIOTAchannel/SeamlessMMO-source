# Stage 5E-A protocol v2 wire plan

対象は Gateway と Unity 間の v2 ワイヤ定義、long 値の受信後状態、表示モデルまでである。`CurrentClientProgressProtocol` は 1 のままにし、`SessionHello2Packet`、Progress command の送信保留・再送、Remote Progress handler 接続は後続の 5E-C/D で扱う。

14 の通常 command は既存 packet 名を維持し、操作入力の後ろに `ProtocolVersion`、`CommandEpoch`、`Sequence`、`ExpectedProgressRevision` をこの順で置く。採取入力は item ID ではなく `GatherNodeId` とし、legacy Gateway は定義済み node から item ID を解決する。legacy int service へ渡る discard/buy/sell の count は 0 以下または `Int32.MaxValue` 超過を拒否してから明示キャストする。

新規 packet は `SessionHello2Packet` と `ProgressTerminalPacket`、既存 `SessionAcceptedPacket` には command/revision metadata を追加する。terminal の要求番号は reply 側の `NextSequence` と混同しない `RequestedSequence` とする。wire にある可変の数・進行値は long に揃え、カタログ、slot、level、skill point などの静的値は int のまま残す。backend と Unity client の同名 packet は並びと型を parity test で固定し、Unity Editor test で `Int32.MaxValue + 1` が packet → state → view model/HUD へそのまま届くことを確認する。
