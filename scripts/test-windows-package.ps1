$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
if (-not $IsWindows) { throw 'This package test requires a Windows runner.' }

$source = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
$evidence = Join-Path $source 'test-results/windows-pr-package'
New-Item -ItemType Directory -Path $evidence -Force | Out-Null
$scratch = Join-Path ([IO.Path]::GetTempPath()) ('tf-zip-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
New-Item -ItemType Directory -Path $scratch | Out-Null
Push-Location $source
try {
    $contract = Get-Content -Raw -LiteralPath 'release-contract.json' | ConvertFrom-Json
    npm install --global "npm@$($contract.npm.version)"
    if ((npm --version).Trim() -ne $contract.npm.version) { throw 'The pinned npm is required.' }
    npm run install:all

    $nodeArchive = Join-Path $scratch $contract.node.sourceArchive
    Invoke-WebRequest -Uri "https://nodejs.org/dist/v$($contract.node.version)/$($contract.node.sourceArchive)" -OutFile $nodeArchive
    $archiveHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $nodeArchive).Hash.ToLowerInvariant()
    if ($archiveHash -cne $contract.node.sourceArchiveSha256) { throw 'Bundled Node archive SHA-256 mismatch.' }
    Expand-Archive -LiteralPath $nodeArchive -DestinationPath $scratch
    $nodeRoot = Join-Path $scratch ([IO.Path]::GetFileNameWithoutExtension($nodeArchive))
    node scripts/build-runtime-bundle.mjs --node-root $nodeRoot --node-archive $nodeArchive
    node scripts/build-launcher.mjs

    $candidateName = 'Unity-TeamForge-Windows'
    $stage = Join-Path $scratch $candidateName
    node scripts/stage-release.mjs --staging $stage
    $zip = Join-Path $scratch "$candidateName.zip"
    Compress-Archive -LiteralPath $stage -DestinationPath $zip -CompressionLevel Optimal
    $zipHash = (Get-FileHash -Algorithm SHA256 -LiteralPath $zip).Hash.ToLowerInvariant()
    [ordered]@{
        sourceCommit = (git rev-parse HEAD).Trim()
        sourceTree = (git rev-parse 'HEAD^{tree}').Trim()
        sha256 = $zipHash
        nodeVersion = $contract.node.version
        runner = $env:RUNNER_OS
    } | ConvertTo-Json | Set-Content -Encoding utf8 -LiteralPath (Join-Path $evidence 'archive-identity.json')

    $extract = Join-Path $scratch 'TeamForge 검증 공간'
    $candidate = Join-Path $extract $candidateName
    Push-Location $scratch
    try {
        & (Join-Path $PSScriptRoot 'verify-current-release-archive.ps1') -ArchivePath $zip
        Expand-Archive -LiteralPath $zip -DestinationPath $extract
        node (Join-Path $candidate 'scripts/validate-public-source.mjs')
        node (Join-Path $candidate 'scripts/verify-runtime-bundle.mjs') --packaged
        node (Join-Path $candidate 'scripts/verify-launcher.mjs') --scratch-root (Join-Path $scratch 'launcher scratch')

        $runtime = Join-Path $candidate 'launcher/win-x64/Runtime'
        $backend = Join-Path $runtime 'backend'
        $bundledNode = Join-Path $runtime 'platforms/win-x64/node.exe'
        $test = Join-Path $source 'project-peer/test/guest-transition-inspection.test.mjs'
        $log = Join-Path $evidence 'host-recovery.tap'
        $previousBackend = $env:TEAMFORGE_TEST_PACKAGED_BACKEND
        try {
            $env:TEAMFORGE_TEST_PACKAGED_BACKEND = $backend
            & $bundledNode --test --test-reporter=tap --test-name-pattern='offline CLI transfers a Host candidate|shipped backend layout|packaged Host entry' $test |
                Tee-Object -FilePath $log
        } finally {
            $env:TEAMFORGE_TEST_PACKAGED_BACKEND = $previousBackend
        }
        if ($LASTEXITCODE -ne 0 -or -not (Select-String -LiteralPath $log -Pattern '^# pass 3$' -Quiet)) {
            throw 'All three bundled offline recovery and preparation scenarios must pass.'
        }
    } finally {
        Pop-Location
    }
} finally {
    Pop-Location
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
