$toolsVersion = "2.80.0"
$protocBase = "$env:USERPROFILE\.nuget\packages\grpc.tools\$toolsVersion\tools\windows_x64"
$protoc = "$protocBase\protoc.exe"
$plugin = "$protocBase\grpc_csharp_plugin.exe"

if (-not (Test-Path $protoc)) {
    Write-Error "protoc not found: $protoc"
    exit 1
}

# サーバー側（Zone 登録）: unity/Assets/_Server/Scripts/Protos
$zoneProtoDir = "$PSScriptRoot\Protos\ZoneManager"
$zoneOutDir = "$PSScriptRoot\..\unity\Assets\_Server\Scripts\Protos"

New-Item -ItemType Directory -Force $zoneOutDir | Out-Null

& $protoc `
    --proto_path=$zoneProtoDir `
    --csharp_out=$zoneOutDir `
    --grpc_out=$zoneOutDir `
    --plugin=protoc-gen-grpc=$plugin `
    "$zoneProtoDir\zone.proto"

Write-Output "Generated to $zoneOutDir"

# クライアント側（認証）: unity/Assets/_Client/Scripts/Protos
$authProtoDir = "$PSScriptRoot\Protos\Auth"
$authOutDir = "$PSScriptRoot\..\unity\Assets\_Client\Scripts\Protos"

New-Item -ItemType Directory -Force $authOutDir | Out-Null

& $protoc `
    --proto_path=$authProtoDir `
    --csharp_out=$authOutDir `
    --grpc_out=$authOutDir `
    --plugin=protoc-gen-grpc=$plugin `
    "$authProtoDir\auth.proto"

Write-Output "Generated to $authOutDir"
