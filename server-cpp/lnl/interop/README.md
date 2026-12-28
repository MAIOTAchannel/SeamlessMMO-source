# LiteNetLib 相互運用試験

公開 API に `std::optional<int> NetManager::mtu(NetPeer peer) const`、`std::optional<ConnectionState> NetManager::connection_state(NetPeer peer) const`、`bool NetManager::is_connected(NetPeer peer) const` を追加した。`state` は受理通知のハンドラ内で相手に切断を依頼し、次の poll 前に Disconnected に変わることを C#・C++ 両方で検査する。`fixed-mtu` は C# と C++ の各端で探索を無効、override を 0 にし、1,024 バイトを確認してチャネル 3 を有効化する。

`run.sh` は C# サーバーと C++ サーバーを入れ替え、各方向で 11 シナリオを実行する。`wrap` は両方式で 40,000 通番を送る。サーバーは ReliableSequenced の途中値 30,783 のエコーを意図的に省略する。クライアントは ReliableUnordered の受信数で次のバッチへ進み、最後に ReliableSequenced の最終値 39,999、単調増加、32,768 件を超える受信を検査する。

## TSan の単一起動

リポジトリ直下の PowerShell で実行する。開発イメージ・ビルドボリュームを共用する。C# のビルドを先に行い、実行コンテナではネットワークを loopback に限定する。この試験で許可されたコンテナ設定は、TSan バイナリだけをプロセス単位で固定配置するために使う。

```powershell
./server-cpp/tools/dev.ps1 cmake -S server-cpp/lnl -B /build/lnl-tsan/standalone -G Ninja -DCMAKE_BUILD_TYPE=Debug -DSEAMLESS_LNL_TSAN=ON
./server-cpp/tools/dev.ps1 cmake --build /build/lnl-tsan/standalone --target lnl_wire_test lnl_interop
./server-cpp/tools/dev.ps1 dotnet build server-cpp/lnl/interop/Interop.csproj --artifacts-path /build/lnl-interop -p:GeneratePackageOnBuild=false -p:SimulateNetwork=true -p:IsTrimmable=false -p:EnableTrimAnalyzer=false
docker run --rm --network none --cap-drop ALL --security-opt no-new-privileges --security-opt seccomp=unconfined -e LNL_TSAN_FIXED_LAYOUT=1 -e LNL_INTEROP_PREBUILT=1 -v "${PWD}:/src:ro" -v seamless-cpp-build:/build -w /src seamless-cpp-dev:latest bash -c 'set -e; ctest --test-dir /build/lnl-tsan/standalone --output-on-failure; bash server-cpp/lnl/interop/run.sh /build/lnl-tsan/standalone'
```

固定配置では各プロセスを 1 回だけ起動し、終了コードと再起動数を出力する。既定コンテナ用ラッパーが再起動する条件は、終了コード 66 かつ出力全体が TSan の `unexpected memory mapping` 診断 1 行の場合に限る。

## 接続規模と UDP 廃棄

`scale/run.sh` は各サーバーを同じ CPU・メモリ制限とクライアントで順に測る。両サーバーとも終了時に peer へ通知する。既定タイムアウトで 9,999 件を 180 秒維持できなければ終了コードは非ゼロになる。名前空間の UDP カウンタを開始、全件確立、サーバー停止直前・直後、クライアント停止後に保存する。停止直前の `sockets-before-server-stop` の末尾列にはソケット別の廃棄件数がある。両サーバーを測定すると全工程と停止区間の廃棄件数を比較し、C++ がいずれかで上回れば終了 1。別走行の比較には `bash server-cpp/lnl/interop/scale/compare.sh <C++測定ディレクトリ> <C#測定ディレクトリ>` を使う。測定コマンドと結果は [第3回レビュー対応報告](../review_net3.md) に記載した。

送信休止と再開の検査では、両言語のクライアントが 32,704 件を送った後で 750 ms アプリ送信を休止し、その間も poll とロジック更新を続ける。loss の LNL_IMPAIRMENT_SEED 指定時は C# 側の損失・遅延シミュレーションに加えて UDP 中継で双方向に廃棄・遅延・複製を行い、終了時に実際の件数を出す。20 回の連続検査は Interop.csproj ビルド後に bash interop/repeat.sh BUILD_DIR で実行する。途中で失敗すると次の回へ進まず終了する。

隔離版の TSan 試験ではワークディレクトリを隔離した lnl のルートに置き、ビルド先に /build/lnl-port-tsan を使う。--security-opt seccomp=unconfined の同じコンテナ内で LNL_TSAN_FIXED_LAYOUT=1 を設定し、setarch "$(uname -m)" -R ctest --test-dir /build/lnl-port-tsan -j1 --output-on-failure と setarch "$(uname -m)" -R bash interop/run.sh /build/lnl-port-tsan を順に実行する。ASLR のホスト設定は変更しない。

反復時は wrap にも中継を通し、各方向の 40,000 件の交換中に廃棄・複製・再順序化が発生しうる。loss は高密度の障害と 100 件送信後の 750 ms 休止、wrap は疎な障害と通番折り返し直前の 750 ms 休止を組み合わせる。loss の反復時は送信間隔 10 ms、通常の長時間試験は 100 ms。どちらも期待する最終件数、本文とチャネル、順序、重複の検査は同じ。
