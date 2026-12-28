# 開発用コンテナの中でコマンドを実行する。
#
#   ./server-cpp/tools/dev.ps1 --build-image        開発用イメージを作る（初回と Dockerfile 変更時）
#   ./server-cpp/tools/dev.ps1 cmake -S server-cpp -B /build/all -G Ninja
#   ./server-cpp/tools/dev.ps1 cmake --build /build/all
#   ./server-cpp/tools/dev.ps1 ctest --test-dir /build/all --output-on-failure
#   ./server-cpp/tools/dev.ps1 --docker-socket dotnet test ...   E2E（Testcontainers）用
#
# リポジトリは /src に、ビルド出力は名前付きボリューム（/build）に置く。
# 並行して作業するときは /build/<作業名> のように出力先を分けること。
#
# cmake の -B や -S を PowerShell が自分の引数と解釈しないよう、param は使わず $args を直接読む。

$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$image = 'seamless-cpp-dev:latest'

$rest = [System.Collections.Generic.List[string]]::new()
$buildImage = $false
$dockerSocket = $false
$leading = $true
foreach ($a in $args) {
    if ($leading -and $a -eq '--build-image') { $buildImage = $true; continue }
    if ($leading -and $a -eq '--docker-socket') { $dockerSocket = $true; continue }
    $leading = $false
    $rest.Add([string]$a)
}

if ($buildImage) {
    docker build -t $image -f (Join-Path $repo 'server-cpp\docker\dev.Dockerfile') (Join-Path $repo 'server-cpp\docker')
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    if ($rest.Count -eq 0) { exit 0 }
}

if ($rest.Count -eq 0) { throw 'コンテナ内で実行するコマンドを指定してください。' }

$dockerArgs = @('run', '--rm', '-v', "${repo}:/src", '-v', 'seamless-cpp-build:/build', '-w', '/src')
if ($dockerSocket) {
    # コンテナからホストの Docker を使う。
    $dockerArgs += @('-v', '/var/run/docker.sock:/var/run/docker.sock',
                     '-e', 'TESTCONTAINERS_HOST_OVERRIDE=host.docker.internal',
                     '--add-host', 'host.docker.internal:host-gateway')
}
$dockerArgs += $image
$dockerArgs += $rest

docker @dockerArgs
exit $LASTEXITCODE
