$ErrorActionPreference = 'Stop'

$repositoryRoot = Split-Path -Parent $PSScriptRoot
$workflowPath = Join-Path $repositoryRoot '.github/workflows/backend-cicd.yml'
$bakePath = Join-Path $repositoryRoot 'docker-bake.hcl'
$backupPath = Join-Path $PSScriptRoot 'k8s/backup-cronjob.yaml'
$runbookPath = Join-Path $repositoryRoot 'docs/operations-runbook.md'

function Require-Match([string] $text, [string] $pattern, [string] $description) {
    if ($text -notmatch $pattern) { throw "Stage6 CI alignment validation failed: $description" }
}

function Assert-Rejected([scriptblock] $assertion, [string] $description) {
    try { & $assertion } catch { return }
    throw "Stage6 CI alignment validation failed: policy self-check accepted $description."
}

function Assert-Workflow([string] $workflow, [string] $bake) {
    Require-Match $workflow '# backend \(\.NET 4 services\) CI/CD\.' 'workflow comment does not describe four services.'
    # The four server images are built by one bake invocation from docker-bake.hcl. Dockerfile paths there
    # are relative to the target context.
    foreach ($entry in @(
        @{ Name = 'seamless-auth'; Context = '.'; Dockerfile = 'backend/gateway/AuthServer/Dockerfile' },
        @{ Name = 'seamless-gateway'; Context = '.'; Dockerfile = 'backend/gateway/GatewayServer/Dockerfile' },
        @{ Name = 'seamless-progress'; Context = '.'; Dockerfile = 'backend/gateway/ProgressServer/Dockerfile' },
        @{ Name = 'seamless-zonemanager'; Context = '.'; Dockerfile = 'backend/gateway/ZoneManagerServer/Dockerfile' }
    )) {
        $target = '(?ms)^target\s+"' + $entry.Name + '"\s*\{[^}]*?^\s*context\s*=\s*"' + [regex]::Escape($entry.Context) +
            '"\s*$[^}]*?^\s*dockerfile\s*=\s*"' + [regex]::Escape($entry.Dockerfile) + '"\s*$[^}]*?^\s*tags\s*=\s*server_tags\("' + $entry.Name + '"\)\s*$'
        Require-Match $bake $target "bake target $($entry.Name) is missing or does not use its reviewed context and Dockerfile."
        Require-Match $bake ('(?ms)^target\s+"' + $entry.Name + '"\s*\{[^}]*?^\s*inherits\s*=\s*\["_server"\]\s*$') "bake target $($entry.Name) does not inherit the arm64 server settings."
    }
    if ([regex]::Matches($bake, '(?m)^target\s+"seamless-(auth|gateway|progress|zonemanager)"').Count -ne 4) {
        throw 'Stage6 CI alignment validation failed: bake file does not contain exactly four server images.'
    }
    Require-Match $bake '(?ms)^group\s+"default"\s*\{\s*^\s*targets\s*=\s*\["seamless-auth",\s*"seamless-gateway",\s*"seamless-progress",\s*"seamless-zonemanager"\]\s*$' 'bake default group does not build all four server images.'
    Require-Match $bake '(?ms)^target\s+"_server"\s*\{\s*^\s*platforms\s*=\s*\["linux/arm64"\]\s*$\s*^\}' 'bake images are not built for linux/arm64.'
    Require-Match $bake ('(?m)^\s*result\s*=\s*\[' + [regex]::Escape('"${IMAGE_PREFIX}/${image}:latest", "${IMAGE_PREFIX}/${image}:${TAG}"') + '\]\s*$') 'bake images are not tagged with latest and the commit SHA.'
    Require-Match $workflow '(?m)^\s*docker buildx bake --builder seamless-ci --push\s*$' 'build job does not push the bake images.'
    Require-Match $workflow ([regex]::Escape(('TAG: $' + '{{ github.sha }}'))) 'build job does not tag images with the current commit SHA.'
    if ([regex]::Matches($workflow, '(?m)^\s*kubectl -n default set image deployment/[^\s]+\s+[^\s]+=\$REPO/[^\s]+:\$TAG\s*$').Count -ne 4) {
        throw 'Stage6 CI alignment validation failed: deploy does not contain exactly four common-SHA image pins.'
    }
    if ([regex]::Matches($workflow, '(?m)^\s*kubectl -n default rollout status deployment/(auth|gateway|progress|zonemanager)\s+--timeout=180s\s*$').Count -ne 4) {
        throw 'Stage6 CI alignment validation failed: deploy does not contain exactly four server rollout checks.'
    }

    Require-Match $workflow ([regex]::Escape(('TAG=$' + '{{ github.sha }}'))) 'deploy tag is not the current commit SHA.'
    # The reviewed base (or the gate1 overlay) is rendered with the catalog load restrictor lifted, pinned to
    # the commit SHA before apply so a failed apply cannot start cached :latest images, then applied.
    Require-Match $workflow '(?m)^\s*kubectl kustomize "\$OVERLAY" --load-restrictor LoadRestrictionsNone \\\s*$' 'deploy does not render the reviewed Kustomize base.'
    Require-Match $workflow ('(?m)^\s*\|\s*sed -E "s#\(\$REPO/seamless-\(auth\|gateway\|progress\|zonemanager\)\):latest#\\1:\$TAG#g" \\\s*$') 'deploy does not pin rendered images to the common SHA tag before apply.'
    Require-Match $workflow '(?m)^\s*\|\s*kubectl apply -f -\s*$' 'deploy does not apply the rendered base.'
    Require-Match $workflow '(?m)^\s*needs:\s*\[build,\s*deploy-config\]\s*$' 'deploy does not wait for the deployment configuration validation.'
    foreach ($deployment in @(
        @{ Name = 'zonemanager'; Container = 'zonemanager'; Image = 'seamless-zonemanager' },
        @{ Name = 'auth'; Container = 'auth'; Image = 'seamless-auth' },
        @{ Name = 'gateway'; Container = 'gateway'; Image = 'seamless-gateway' },
        @{ Name = 'progress'; Container = 'progress'; Image = 'seamless-progress' }
    )) {
        $setImage = '(?m)^\s*kubectl -n default set image deployment/' + $deployment.Name + '\s+' + $deployment.Container + '=\$REPO/' + $deployment.Image + ':\$TAG\s*$'
        Require-Match $workflow $setImage "$($deployment.Name) is not pinned to the common SHA tag."
        Require-Match $workflow ('(?m)^\s*kubectl -n default rollout status deployment/' + $deployment.Name + '\s+--timeout=180s\s*$') "$($deployment.Name) rollout is missing."
    }
}

function Assert-LocalComposeAuth([string] $compose) {
    $match = [regex]::Match($compose, '(?ms)^  auth:\s*\r?\n(?<body>(?:(?!^  [a-z][a-z0-9_-]*:\s*$).)*)(?=^  [a-z][a-z0-9_-]*:\s*$|\z)')
    if (-not $match.Success) { throw 'Stage6 CI alignment validation failed: missing local Auth service.' }
    $body = $match.Groups['body'].Value
    Require-Match $body '(?m)^      context: \.\./\.\.\s*$' 'Auth must use root build context.'
    Require-Match $body '(?m)^      dockerfile: backend/gateway/AuthServer/Dockerfile\s*$' 'Auth Dockerfile path changed.'
    Require-Match $body '(?m)^      AUTH_ENVIRONMENT: Development\s*$' 'local Auth must explicitly use Development.'
    Require-Match $body '(?m)^      AUTH_TOKEN_SECRET: \$\{AUTH_TOKEN_SECRET:\?required\}\s*$' 'local Auth token must be externally provided.'
    Require-Match $body '(?m)^      - "127\.0\.0\.1:7070:7070"\s*$' 'local Auth port must bind loopback.'
    if ($body -match '(?im)^\s*AUTH_TLS_TERMINATED_BY_PROXY\s*:') { throw 'Stage6 CI alignment validation failed: local Auth cannot claim proxy TLS termination.' }
    if ([regex]::Matches($body, '(?m)^      - "[^"\r\n]*:7070"\s*$').Count -ne 1) { throw 'Stage6 CI alignment validation failed: unexpected Auth port mapping.' }
}

function Assert-BackupManifest([string] $backup) {
    $stampReference = '$' + '{stamp}'
    $backupCommand = 'sqlite3 /auth-data/auth.db ".backup ' + [char]39 + '/backup/auth/auth-' + $stampReference + '.db' + [char]39 + '"'
    $integrityCommand = 'sqlite3 "/backup/auth/auth-' + $stampReference + '.db" "PRAGMA integrity_check;" | grep -qx ok'
    Require-Match $backup '(?m)^\s*name:\s*seamless-sqlite-backup\s*$' 'existing CronJob name changed.'
    Require-Match $backup '(?m)^\s*schedule:\s*"0 4 \* \* \*"\s*$' 'daily schedule changed.'
    Require-Match $backup '(?m)^\s*concurrencyPolicy:\s*Forbid\s*$' 'concurrency policy changed.'
    Require-Match $backup '(?m)^\s*successfulJobsHistoryLimit:\s*3\s*$' 'successful history retention changed.'
    Require-Match $backup '(?m)^\s*failedJobsHistoryLimit:\s*3\s*$' 'failed history retention changed.'
    Require-Match $backup '(?m)^\s*backoffLimit:\s*2\s*$' 'backoff limit changed.'
    Require-Match $backup '(?ms)podAffinity:.*?matchLabels:\s*\r?\n\s*app:\s*seamless-auth\s*\r?\n\s*topologyKey:\s*kubernetes\.io/hostname' 'backup is not affined to the Auth pod.'
    Require-Match $backup '(?ms)-\s+name:\s*auth-data\s*\r?\n\s+mountPath:\s*/auth-data\s*\r?\n\s+readOnly:\s*true' 'auth-data mount is not read-only.'
    Require-Match $backup '(?ms)-\s+name:\s*auth-data\s*\r?\n\s+persistentVolumeClaim:\s*\r?\n\s+claimName:\s*auth-data\s*\r?\n\s+readOnly:\s*true' 'auth-data PVC is not read-only.'
    Require-Match $backup ([regex]::Escape($backupCommand)) 'Auth SQLite online backup command is missing.'
    Require-Match $backup ([regex]::Escape($integrityCommand)) 'Auth backup integrity check is missing.'
    Require-Match $backup ([regex]::Escape('ls -1t /backup/auth/*.db | tail -n +15 | xargs -r rm -f')) '14-generation Auth retention is missing.'
    if ($backup -match '(?i)gateway-data|progress\.db|/backup/progress') {
        throw 'Stage6 CI alignment validation failed: Auth-only backup still references a removed Gateway/Progress SQLite path.'
    }
}

function Assert-OrderedFragments([string] $text, [string[]] $fragments, [string] $description) {
    $lastIndex = -1
    foreach ($fragment in $fragments) {
        $index = $text.IndexOf($fragment, [StringComparison]::Ordinal)
        if ($index -lt 0 -or $index -le $lastIndex) { throw "Stage6 CI alignment validation failed: $description" }
        $lastIndex = $index
    }
}

function Assert-AuthRestoreRunbook([string] $runbook) {
    Require-Match $runbook ([regex]::Escape('set -euo pipefail')) 'Auth restore shell does not stop on a failed command.'
    Require-Match $runbook ([regex]::Escape('for suffix in "" "-wal" "-shm"')) 'Auth restore does not preserve WAL and SHM handling.'
    Require-Match $runbook ([regex]::Escape('persistentVolumeClaim: { claimName: auth-data }')) 'Auth restore does not mount auth-data.'
    Require-Match $runbook ([regex]::Escape('persistentVolumeClaim: { claimName: seamless-backups }')) 'Auth restore does not mount backups.'
    Require-Match $runbook ([regex]::Escape('archive already exists')) 'Auth restore does not reject an archive collision.'
    Require-Match $runbook ([regex]::Escape('\$archive')) 'Auth restore does not preserve the archive path in the restore Pod.'
    Require-Match $runbook ([regex]::Escape('backup does not exist')) 'Auth restore does not reject a missing backup candidate.'
    Require-Match $runbook ([regex]::Escape('sqlite3 /auth-data/auth.db "PRAGMA integrity_check;" | grep -qx ok')) 'Auth restore does not verify the restored database.'
    Assert-OrderedFragments $runbook @(
        'set -euo pipefail',
        'kubectl -n default scale deployment/auth --replicas=0',
        'kubectl -n default wait --for=delete pod -l app=seamless-auth --timeout=120s',
        'candidate="/backup/auth/auth-',
        '[ -f "\$candidate" ]',
        'sqlite3 "\$candidate" "PRAGMA integrity_check;" | grep -qx ok',
        'archive="/backup/auth/replaced-',
        'for suffix in "" "-wal" "-shm"',
        'cp "\$candidate" /auth-data/auth.db',
        'sqlite3 /auth-data/auth.db "PRAGMA integrity_check;" | grep -qx ok',
        'kubectl -n default wait --for=jsonpath=',
        'kubectl -n default scale deployment/auth --replicas=1',
        'kubectl -n default rollout status deployment/auth --timeout=180s'
    ) 'Auth restore does not retain the stop, restore, verify, and restart order.'
}

function Get-Documents([string] $yaml) {
    return @($yaml -split '(?m)^---\s*$' | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
}

function Test-Resource([string] $document, [string] $kind, [string] $name) {
    return $document -match ('(?m)^kind:\s*' + [regex]::Escape($kind) + '\s*$') -and
        $document -match ('(?ms)^metadata:\s*\r?\n(?:(?!^[^\s]).)*?^\s+name:\s*' + [regex]::Escape($name) + '\s*$')
}

function Get-ResourceName([string] $document) {
    if ($document -match '(?ms)^metadata:\s*\r?\n(?:(?!^[^\s]).)*?^\s+name:\s*(?<name>[^\s#]+)\s*$') { return $Matches.name }
    throw 'Stage6 CI alignment validation failed: rendered resource has no metadata.name.'
}

function Assert-BaseRender([string] $rendered) {
    $documents = Get-Documents $rendered
    foreach ($name in @('progress', 'auth', 'gateway', 'zonemanager')) {
        if (@($documents | Where-Object { Test-Resource $_ 'Deployment' $name }).Count -ne 1) {
            throw "Stage6 CI alignment validation failed: base must render exactly one $name Deployment."
        }
    }
    foreach ($resource in @(@{ Kind = 'Service'; Name = 'auth' }, @{ Kind = 'PersistentVolumeClaim'; Name = 'auth-data' })) {
        if (@($documents | Where-Object { Test-Resource $_ $resource.Kind $resource.Name }).Count -ne 1) {
            throw "Stage6 CI alignment validation failed: base must render exactly one Auth $($resource.Kind)."
        }
    }
    $networkPolicies = @($documents | Where-Object { $_ -match '(?m)^kind:\s*NetworkPolicy\s*$' })
    if ($networkPolicies.Count -eq 0) { throw 'Stage6 CI alignment validation failed: base renders no NetworkPolicy.' }
    $networkPolicyNames = @($networkPolicies | ForEach-Object { Get-ResourceName $_ })
    if (@($networkPolicyNames | Sort-Object -Unique).Count -ne $networkPolicyNames.Count) {
        throw 'Stage6 CI alignment validation failed: base renders duplicate NetworkPolicy names.'
    }
}

$workflow = [IO.File]::ReadAllText($workflowPath)
$bake = [IO.File]::ReadAllText($bakePath)
$backup = [IO.File]::ReadAllText($backupPath)
$runbook = [IO.File]::ReadAllText($runbookPath)
$compose = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'docker/docker-compose.yml'))

Assert-Workflow $workflow $bake
Assert-LocalComposeAuth $compose
Assert-BackupManifest $backup
Assert-AuthRestoreRunbook $runbook
Assert-Rejected { Assert-Workflow $workflow ($bake -replace 'backend/gateway/ProgressServer/Dockerfile', 'backend/RemovedProgressServer/Dockerfile') } 'a missing Progress build image'
Assert-Rejected { Assert-Workflow $workflow ($bake -replace ':\$\{TAG\}', ':latest') } 'images that are not tagged with the commit SHA'
Assert-Rejected { Assert-Workflow $workflow ($bake -replace '(?ms)(target\s+"seamless-progress"\s*\{\s*)inherits\s*=\s*\["_server"\]', '$1') } 'a Progress image that does not inherit arm64'
Assert-Rejected { Assert-Workflow $workflow ($bake -replace 'group "default"', 'group "servers"') } 'a server group that plain bake does not build'
Assert-Rejected { Assert-Workflow $workflow ($bake -replace '"linux/arm64"', '"linux/amd64"') } 'images built for another platform'
Assert-Rejected { Assert-Workflow ($workflow -replace 'bake --builder seamless-ci --push', 'bake --builder seamless-ci') $bake } 'a build that does not push'
Assert-Rejected { Assert-Workflow ($workflow -replace 'deployment/progress    progress=\$REPO/seamless-progress:\$TAG', 'deployment/progress    progress=$REPO/seamless-progress:other') $bake } 'a Progress image pinned to another tag'
Assert-Rejected { Assert-Workflow ($workflow -replace '(?m)^\s*kubectl -n default rollout status deployment/progress\s+--timeout=180s\s*\r?\n', '') $bake } 'a missing Progress rollout'
Assert-Rejected { Assert-Workflow ($workflow -replace '(?m)^\s*\|\s*sed -E [^\r\n]*\r?\n', '') $bake } 'an apply of unpinned :latest images'
Assert-Rejected { Assert-Workflow ($workflow -replace 'needs:\s*\[build,\s*deploy-config\]', 'needs: build') $bake } 'a deploy that skips configuration validation'
Assert-Rejected { Assert-LocalComposeAuth ($compose -replace 'AUTH_ENVIRONMENT: Development', 'AUTH_ENVIRONMENT: Production') } 'Auth without the local Development setting'
Assert-Rejected { Assert-LocalComposeAuth ($compose -replace '127\.0\.0\.1:7070:7070', '0.0.0.0:7070:7070') } 'Auth exposed beyond loopback'
Assert-Rejected { Assert-LocalComposeAuth ($compose -replace 'AUTH_ENVIRONMENT: Development', "AUTH_ENVIRONMENT: Development`n      AUTH_TLS_TERMINATED_BY_PROXY: true") } 'a claimed TLS proxy'
Assert-Rejected { Assert-LocalComposeAuth ($compose -replace '\$\{AUTH_TOKEN_SECRET:\?required\}', 'insecure') } 'an embedded Auth token'
Assert-Rejected { Assert-BackupManifest ($backup + "`n# gateway-data") } 'a Gateway PVC reference'
Assert-Rejected { Assert-BackupManifest ($backup -replace 'auth\.db', 'progress.db') } 'a Progress SQLite file reference'
Assert-Rejected { Assert-BackupManifest ($backup + "`n# /backup/progress") } 'a Progress backup directory reference'

$rendered = (& kubectl kustomize (Join-Path $PSScriptRoot 'k8s') --load-restrictor LoadRestrictionsNone 2>$null) -join "`n"
if ($LASTEXITCODE -ne 0) { throw 'Stage6 CI alignment validation failed: kubectl kustomize deploy/k8s failed.' }
Assert-BaseRender $rendered

Write-Output 'Stage6 CI and backup alignment validation passed.'
