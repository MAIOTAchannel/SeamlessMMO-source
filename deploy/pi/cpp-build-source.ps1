function Get-VerifiedCppBuildSource {
    param([string]$Root, [string]$ExpectedCommit)

    $requiredFiles = 'backend/gateway/GatewayServer/items.json',
        'backend/gateway/GatewayServer/quests.json',
        'backend/gateway/GatewayServer/skills.json',
        'backend/gateway/ProgressServer/reward-catalog.json',
        'deploy/docker/cpp.Dockerfile',
        'deploy/docker/cpp.Dockerfile.dockerignore',
        'deploy/docker/progress-ready'
    $paths = @('server-cpp', 'backend/Protos') + $requiredFiles
    $commit = git -C $Root rev-parse --verify HEAD
    if ($ExpectedCommit -and $commit -ne $ExpectedCommit) {
        throw 'Check out the approved release in a separate workspace before running this command.'
    }
    $dirty = git --no-optional-locks -C $Root status --porcelain=v1 --untracked-files=all --ignore-submodules=none -- @paths
    if ($dirty) {
        throw "C++ release inputs must match the approved commit:`n$($dirty -join "`n")"
    }
    $files = @(git -C $Root -c core.quotepath=false ls-tree -r --name-only $commit -- @paths)
    $missing = @($requiredFiles | Where-Object { $_ -cnotin $files })
    if ($missing) {
        throw "The approved commit is missing required C++ build inputs: $($missing -join ', ')"
    }
    [pscustomobject]@{ Commit = $commit; Paths = $paths; Files = $files }
}
