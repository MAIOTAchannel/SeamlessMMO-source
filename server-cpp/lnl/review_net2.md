# LiteNetLib 再レビュー対応

公開 API のシグネチャ変更はない。Gateway / ZoneServer が受け取るチャネル 3 の受信ハンドラ例外・完成予約解放失敗の切断理由は `DisconnectReason::invalid_protocol` になった。ローカルで切断した peer は終了応答またはタイムアウトまで接続枠を使う。満員時の要求イベントでは `accept` の戻り値を確認し、必要なら理由付きで拒否する。

## 指摘と回帰試験

正本は `third_party/Seamless.LiteNetLib.Bounded/LiteNetLib/`。番号は再レビュー依頼に対応する。試験名は `tests/protocol_test.cpp` にある。

|番号|修正した動作|照合した C# 正本、追加・拡張した試験|
|---|---|---|
|1|完成予約をアプリ参照と独立に回収できるようにした。受信ハンドラが保持後に throw すると poll 中に一度だけ解放する。正常配送は最終参照の解放まで予約を保持する。|NetManager.cs 301–329、契約試験 350。ReviewRetainedEventOnListenerException|
|2|完成予約の解放失敗で当該 peer を policy_fault とし、InvalidProtocol の切断イベントに二次例外の隔離フラグを引き継ぐ。|NetPacketReader.cs 42、NetManager.cs 331、契約試験 435。ReviewDisconnectExceptionAfterRecycleFault|
|3|受理時に接続用時計を開始する。要求待機 4,900 ms と受理後 150 ms の組み合わせで接続を維持する。|LiteNetManager.cs 674、LiteNetPeer.cs 432, 1441。ReviewNewConnectionStartsTimeoutAtAcceptance|
|4|受理時に peer の接続要求データの容量を返却する。利用側へ渡した要求イベントは独立したスナップショット。|LiteNetManager.cs 674, 683。ReviewAcceptedRequestStorage|
|5|定期更新と次の断片の取り込みで同じ期限掃除を呼ぶ。更新を挟まず同じ ID で新規組立が始まる。|LiteNetPeer.cs 935, 1437。ExpiryWhenNextFragmentArrivesBeforeUpdate|
|6|移動イベントの配送待ちは Connected のタイムアウト判定を外す。poll 時に索引と受信時計を更新する。|LiteNetPeer.cs 288, 1438。MovingPeerSurvivesDelayedPoll は仮想時計で 8 秒保留|
|7|時刻が一致した場合の逆順バイト走査は、大きいバイトの後にも残りを調べる。|LiteNetPeer.cs 1224–1234。EqualTimeTieScansPastLargerRemoteByte|
|8|一般チャネルの既存組立で part 重複・断片数・配送方式・チャネルの不一致を局所的に破棄する。同じ ID がチャネル 3 にまたがる場合は異常として切断する。|LiteNetPeer.cs 940, 992–1015。GeneralChannelDiscardsDuplicateAndChangedMetadata|
|9|未知 peer の ShutdownOk / Empty に PeerNotFound を返す。Merged の子は peer の処理範囲に限定し、入れ子を明示スタックで順次処理する。|LiteNetManager.cs 1011、LiteNetPeer.cs 1301。UnknownPeerControlPacketsGetPeerNotFound、NestedMergedUsesPeerScope|
|10|endpoint から ID をハッシュ検索し、ID で peer 表を引く。受付数はカウンタで判定する。保留中・拒否終了待ちと、発信中・確立済み・通常切断待ちを別枠で数える。両枠の合計が管理中 peer の絶対上限（既定 10,127）。ソケットの送受信に各 1 MiB を要求し、更新時のチャネル探索は処理待ちのチャネルに限定する。|LiteNetManager.HashSet.cs 215、LiteNetManager.Socket.cs 405。ClosingPeerKeepsConnectionSlotUntilErased、下記実測|
|11|C# の実クライアントで Release C++ と正本 C# の各サーバーを比較した。|interop/scale の比較試験|

## ビルドと相互運用

README の単独 CMake 構成で `lnl_wire_test` と `lnl_interop` をビルド。通常と ASan+UBSan は GoogleTest の各ケースを個別登録し、TSan は起動ラッパー内で同じ全ケースを実行する。TSan のラッパーは、この環境で確認済みの main 到達前のマッピング／ローダー起動失敗に限って再起動する。

`interop/run.sh` の 9 シナリオは reject、timeout、stop、reconnect、simultaneous、migration、limit、wrap、loss。それぞれ C# サーバーと C++ サーバーの両方で実行する。wrap では両端から ReliableUnordered と ReliableSequenced を各 40,000 メッセージ送る。受信側は unordered の重複・欠落、sequenced の単調性・最終値と、受信件数が 32,768 を上回ることを確認する。

|構成|単体試験|C# 相互運用|wrap の実測（4 受信端すべて）|
|---|---:|---:|---|
|Debug|47/47|18/18|unordered 40,000、sequenced 40,000、最終通番 39,999|
|ASan + UBSan|47/47|18/18|同上|
|TSan|47/47（CTest 1/1 ラッパー）|18/18|同上|

3 構成ともビルド・CTest・相互運用スクリプトの終了コードは 0。C++ ビルドログに警告なし。実行ログは各構成の `standalone/net2-{build,tests,interop}.log`。TSan の GoogleTest 件数は `standalone/Testing/Temporary/LastTest.log` にも記録されている。

## 9,999 接続の比較

Release のサーバーと C# manual-mode のクライアント群を同じ隔離コンテナで実行。IPv4 loopback、2 CPU 相当、2 GiB、既定 DisconnectTimeout 5,000 ms。クライアントを 4 個ずつ追加して、全クライアントの PollEvents / ManualUpdate を継続する。全件確立から 180 秒間の最小同時接続数をサーバーとクライアントの両方で記録した。クライアントは同一宛先への peer を参照同一性で数える。予備実行で NetPeer のエンドポイント等価比較が別クライアントの peer を同じものとして数えたため、その実行は中止して集計から除いた。

|サーバー|確立累計|保持期間の最小（サーバー／クライアント）|終了時の同時数|クライアント測定の保持時間|切断数（両側）|名前空間の UDP RcvbufErrors 増分|
|---|---:|---:|---:|---:|---:|---:|
|C++ Release（最終ビルド）|9,999|9,999 / 9,999|9,999|180,022 ms|0|0|
|C# Release|9,999|9,999 / 9,999|9,999|180,024 ms|0|0|

生ログは開発コンテナの `/build/lnl/scale-cpp-9999-vf36QW/` と `/build/lnl/scale-cs-9999-glPPNt/` にある。最終ビルドで再測定する前の C++ 比較走行も保持 180,037 ms・両側 9,999 件・切断 0（`/build/lnl/scale-cpp-9999-ghABRd/`）。各ディレクトリに秒ごとの server.log / client.log と、名前空間全体の UDP カウンタを保存した。今回の接続維持条件では同等だった。本番 Gateway のゲームデータ量・遅延・メモリ使用量はこの試験の測定対象外。

### 再実行（リポジトリ直下の PowerShell）

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp/lnl -B /build/lnl/release -G Ninja -DCMAKE_BUILD_TYPE=Release
./server-cpp/tools/dev.ps1 cmake --build /build/lnl/release --target lnl_scale
./server-cpp/tools/dev.ps1 dotnet build server-cpp/lnl/interop/scale/Scale.csproj -c Release --artifacts-path /build/lnl-interop -p:GeneratePackageOnBuild=false -p:IsTrimmable=false -p:EnableTrimAnalyzer=false
docker run --rm --network none --cpus 2 --memory 2g -v "${PWD}:/src:ro" -v seamless-cpp-build:/build -w /src seamless-cpp-dev:latest bash server-cpp/lnl/interop/scale/run.sh 9999
```

## 残る差

C++ では利用側が保持した `shared_ptr<const Event>` のデータは不変で、ハンドラ例外後も参照がある間は読める。フォークの reader は recycle 時にクリアされる。完成予約は両方とも例外処理中に回収する。C++ の接続枠・保留枠・断片保持量には README 記載の資源上限がある。独立レビューで別途挙がった netpacket の byte 配列長・未登録 hash は担当範囲外。
