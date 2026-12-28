# ProgressServer C++ placements 検証報告

Canonical V6 の prepare、activate、close、switch、prepared/cancel、orphan/close はすべて実装済みで、159 HTTP 要求のステータス・本文・主要ヘッダーと終了後の43テーブルが C# と一致しました。未実装の経路はありません。SQL の順序、ユーザー単位のディスパッチ、cutover/user/世代/配置のロック、fencing token、再送判定を C# に合わせています。配置サービス固有の監査出力は C# に無く、保存失敗は zone_placement として計測します。

- 並行要求40件と別途のロック保持試験を実施。switch の再送で記録が1行であること、ユーザー間で同じ配置 ID を使っても独立して完了すること、bob がロック待機中でも carol が完了すること、残高と既存イベントが維持されることを確認しました。
- 相互運用は C# で prepare/activate、C++ で switch と再送、C# で close と再送を実行し、全件 C# の応答と43テーブルに一致しました。生成時刻 created_at は直近の時刻であることを検査してから比較用に固定しました。
- 6経路ごとに本文あり・Content-Type 無し、text/plain、+json、不正な charset を照合しました。24件が一致し、順に 415、415、200、500 でした。未知の JSON プロパティは C# DTO バインドの実測に合わせて無視します。
- 共通基盤は Canonical 起動時の版と指紋を保持し、runtime_allowed が版・指紋・PostgreSQL メジャーを毎回照合してから cutover を検査します。指紋の変更と復元を試し、両要求が HTTP 200/Unavailable で、新規の配置行が作られないことを確認しました。DB の数値読み取りは OID を検査します。
- 比較範囲は Canonical V6 です。V7、IsolatedProof、意図的に起こしたデッドロック、非既定の DB 分離レベル、ネットワーク障害での応答は未試験です。IsolatedProof では既存 C++ 基盤の条件で配置経路が登録されません。配置の C# 試験に列型を壊すケースはありませんでした。

## 実行記録

通常 C++ ビルド

    ./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/progress-placements -G Ninja '-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress'
    ./server-cpp/tools/dev.ps1 cmake --build /build/progress-placements -j 2
    ./server-cpp/tools/dev.ps1 ctest --test-dir /build/progress-placements --output-on-failure

末尾は [72/72] Linking CXX executable progress/seamless_progress_tests と 100% tests passed, 0 tests failed out of 91。通常の比較用再リンクは placements.log の [52/52] Linking CXX executable progress/seamless-progress。いずれも C++ の警告なし。

ASan / UBSan

    ./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/progress-placements/asan -G Ninja '-DSEAMLESS_ONLY_MODULES=common;netpacket;gameshared;progress' -DSEAMLESS_SANITIZE=ON -DCMAKE_BUILD_TYPE=Debug
    ./server-cpp/tools/dev.ps1 cmake --build /build/progress-placements/asan -j 2
    ./server-cpp/tools/dev.ps1 ctest --test-dir /build/progress-placements/asan --output-on-failure

末尾は [93/93] Linking CXX executable progress/seamless-progress と 100% tests passed, 0 tests failed out of 91。

C# 参照試験

    ./server-cpp/tools/dev.ps1 dotnet test backend/gateway/ProgressServer.Tests/ProgressServer.Tests.csproj --artifacts-path /build/progress-placements-ref --filter FullyQualifiedName~ZonePlacementSwitchCanonicalTests -v:q
    ./server-cpp/tools/dev.ps1 --docker-socket dotnet test backend/gateway/ProgressServer.Tests/ProgressServer.Tests.csproj --no-build --artifacts-path /build/progress-placements-ref --filter FullyQualifiedName~PlacementPostgresTests -v:q

末尾は Passed: 3 / Failed: 0 と Passed: 28 / Failed: 0。ハッシュ期待値は C# の固定ベクトル試験で確認しました。

比較基盤

    $env:PROGRESS_COMPARE_CPP_BUILD='/build/progress-placements'
    $env:PROGRESS_COMPARE_REF_BUILD='/build/progress-placements-ref'
    python -u server-cpp/progress/tests/compare/run.py placements
    python -u server-cpp/progress/tests/compare/run.py placements-interoperability
    python -u server-cpp/progress/tests/compare/run.py placements-runtime-gate
    $env:PROGRESS_COMPARE_PREBUILT='1'
    python -u server-cpp/progress/tests/compare/run.py foundation normal-envelope trade-session

各実行の末尾は SIGTERM exit 0 が両側で1行ずつ、Compared 43 tables、プロセス終了0。共通回帰の先行試行は共有更新前のオブジェクトを含み空 DB の起動検査で139になったため棄却し、再構成と再リンク後の単独再実行で空 DB の終了78と上記の一致を確認しました。
