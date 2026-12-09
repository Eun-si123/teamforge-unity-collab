param(
    [ValidateSet('doctor', 'install', 'server', 'dev', 'test', 'smoke', 'verify', 'verify-release', 'unity-test')]
    [string]$Command = 'doctor',
    [switch]$Lan,
    [switch]$GenerateToken,
    [string]$UnityProject = '',
    [string]$UnityEditorPath = ''
)

$ErrorActionPreference = 'Stop'
$Root = Split-Path -Parent $PSScriptRoot
$Npm = (Get-Command npm.cmd -ErrorAction SilentlyContinue)
if (-not $Npm) { $Npm = (Get-Command npm -ErrorAction SilentlyContinue) }
$Node = Get-Command node -ErrorAction SilentlyContinue

function Write-Check([bool]$Ok, [string]$Name, [string]$Detail) {
    $mark = if ($Ok) { '[PASS]' } else { '[FAIL]' }
    Write-Host "$mark $Name - $Detail"
}

function Assert-Tooling {
    if (-not $Node) { throw 'A supported Node.js LTS (22 or 24) is required for developer CLI commands.' }
    if (-not $Npm) { throw 'npm is required. Install Node.js with npm, then run this command again.' }
    $versionText = (& node --version).Trim().TrimStart('v')
    $parsedVersion = [version]$versionText
    $minimumVersions = @{
        22 = [version]'22.23.2'
        24 = [version]'24.18.1'
    }
    if (-not $minimumVersions.ContainsKey($parsedVersion.Major) -or
        $parsedVersion -lt $minimumVersions[$parsedVersion.Major]) {
        throw "A security-patched Node.js LTS is required (>=22.23.2 <23 or >=24.18.1 <25). Current: $versionText"
    }
}

function Ensure-Dependencies {
    Assert-Tooling
    if (-not (Test-Path (Join-Path $Root 'server\node_modules\ws\package.json'))) {
        Write-Host 'Installing TeamForge server dependencies (first run only)...'
        & $Npm.Source --prefix (Join-Path $Root 'server') ci --ignore-scripts --workspaces=false
        if ($LASTEXITCODE -ne 0) { throw 'Server dependency installation failed.' }
    }
    if (($Command -in @('test', 'smoke', 'verify', 'verify-release')) -and
        -not (Test-Path (Join-Path $Root 'project-peer\node_modules\ws\package.json'))) {
        Write-Host 'Installing TeamForge project-peer dependencies (first run only)...'
        & $Npm.Source --prefix (Join-Path $Root 'project-peer') ci --ignore-scripts --workspaces=false
        if ($LASTEXITCODE -ne 0) { throw 'Project Peer dependency installation failed.' }
    }
}

function Ensure-LanToken {
    if (-not [string]::IsNullOrWhiteSpace($env:TEAMFORGE_AUTH_TOKEN)) { return }
    if (-not $GenerateToken) {
        throw 'LAN mode requires TEAMFORGE_AUTH_TOKEN. Use -GenerateToken to create a temporary token and copy it to the clipboard.'
    }

    $bytes = New-Object byte[] 32
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    $env:TEAMFORGE_AUTH_TOKEN = [Convert]::ToBase64String($bytes)
    if (Get-Command Set-Clipboard -ErrorAction SilentlyContinue) {
        $env:TEAMFORGE_AUTH_TOKEN | Set-Clipboard
        Write-Host 'Generated a temporary LAN Bearer token and copied it to the clipboard.'
    } else {
        Write-Host 'Generated a temporary LAN Bearer token for this server process.'
        Write-Host 'Clipboard integration is unavailable; set TEAMFORGE_AUTH_TOKEN yourself before sharing access.'
    }
}

function Resolve-UnityProjectPath {
    if (-not [string]::IsNullOrWhiteSpace($UnityProject)) {
        return (Resolve-Path $UnityProject).Path
    }
    return (Resolve-Path (Join-Path $Root 'unity-project')).Path
}

function Resolve-UnityEditorPath([string]$ProjectPath) {
    $editorOverride = if (-not [string]::IsNullOrWhiteSpace($UnityEditorPath)) {
        $UnityEditorPath
    } else {
        $env:UNITY_EDITOR
    }
    if (-not [string]::IsNullOrWhiteSpace($editorOverride)) {
        $editorFile = Get-Item -LiteralPath $editorOverride -ErrorAction SilentlyContinue
        if ($editorFile -isnot [System.IO.FileInfo]) {
            throw "Unity Editor override is not an existing file: $editorOverride"
        }
        return $editorFile.FullName
    }

    $versionFile = Join-Path $ProjectPath 'ProjectSettings\ProjectVersion.txt'
    $version = ''
    if (Test-Path $versionFile) {
        $line = Get-Content $versionFile | Where-Object { $_ -like 'm_EditorVersion:*' } | Select-Object -First 1
        if ($line) { $version = ($line -split ':', 2)[1].Trim() }
    }

    $programFiles = ${env:ProgramFiles}
    if (-not [string]::IsNullOrWhiteSpace($version) -and -not [string]::IsNullOrWhiteSpace($programFiles)) {
        $exact = Join-Path $programFiles "Unity\Hub\Editor\$version\Editor\Unity.exe"
        if (Test-Path $exact) { return $exact }
    }

    if (-not [string]::IsNullOrWhiteSpace($programFiles)) {
        $hubRoot = Join-Path $programFiles 'Unity\Hub\Editor'
        if (Test-Path $hubRoot) {
            $candidate = Get-ChildItem $hubRoot -Directory -ErrorAction SilentlyContinue |
                Where-Object { $_.Name -like '6000.3.*' } |
                Sort-Object Name -Descending |
                ForEach-Object { Join-Path $_.FullName 'Editor\Unity.exe' } |
                Where-Object { Test-Path $_ } |
                Select-Object -First 1
            if ($candidate) { return $candidate }
        }
    }

    throw 'Unity 6000.3 Editor was not found. Pass -UnityEditorPath or set the UNITY_EDITOR environment variable.'
}

function Invoke-UnityEditModeTests {
    $project = Resolve-UnityProjectPath
    $editor = Resolve-UnityEditorPath $project
    $resultsRoot = Join-Path $Root 'test-results'
    New-Item -ItemType Directory -Force -Path $resultsRoot | Out-Null
    # Bind artifacts to this invocation. Parallel runs must not read, remove,
    # or overwrite one another's evidence, including a failed Editor's log.
    $resultsDir = Join-Path $resultsRoot ('unity-editmode-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $resultsDir | Out-Null
    $results = Join-Path $resultsDir 'unity-editmode-results.xml'
    $log = Join-Path $resultsDir 'unity-editmode.log'

    Write-Host "Unity:   $editor"
    Write-Host "Project: $project"
    Write-Host 'Running EditMode tests without manual Test Runner clicks...'
    $arguments = @(
        '-batchmode',
        '-nographics',
        '-projectPath', ('"{0}"' -f $project),
        '-runTests',
        '-testPlatform', 'EditMode',
        '-testResults', ('"{0}"' -f $results),
        '-logFile', ('"{0}"' -f $log)
    )

    # WaitForExit on the returned Unity process handle waits for Unity.exe only.
    # The Start-Process tree-wait option can hang on Unity's persistent dotnet
    # helpers after the Editor has already exited.
    $process = Start-Process -FilePath $editor -ArgumentList $arguments -PassThru -WindowStyle Hidden
    try {
        $process.WaitForExit()
        $exitCode = $process.ExitCode
    }
    finally {
        $process.Dispose()
    }
    Write-Host "Results: $results"
    Write-Host "Log:     $log"
    Write-Host "Unity exit code: $exitCode"
    if ($exitCode -ne 0) { throw "Unity EditMode tests failed with exit code $exitCode." }
    if (-not (Test-Path -LiteralPath $results -PathType Leaf)) {
        throw "Unity exited successfully without producing EditMode results: $results"
    }
    Assert-UnityEditModeResult $results
}

function Assert-UnityEditModeResult([string]$results) {
    [xml]$resultXml = Get-Content -LiteralPath $results -Raw -Encoding UTF8
    $testRun = $resultXml.SelectSingleNode('/test-run')
    if ($null -eq $testRun -or -not $testRun.HasAttribute('result')) {
        throw "Unity EditMode results do not contain a valid test-run root: $results"
    }
    $summary = @{}
    foreach ($attribute in @('total', 'passed', 'failed', 'skipped', 'inconclusive')) {
        $text = $testRun.GetAttribute($attribute)
        $value = 0
        if ($text -cnotmatch '\A[0-9]+\z' -or -not [int]::TryParse($text, [ref]$value)) {
            throw "Unity EditMode results contain an invalid or missing '$attribute' count: $results"
        }
        $summary[$attribute] = $value
    }
    if ($summary.total -ne ([long]$summary.passed + $summary.failed + $summary.skipped + $summary.inconclusive)) {
        throw "Unity EditMode results contain inconsistent test counts."
    }
    $observed = @{ Passed = 0; Failed = 0; Skipped = 0; Inconclusive = 0 }
    $hasIgnoredCase = $false
    foreach ($case in $testRun.SelectNodes('.//test-case')) {
        $outcome = $case.GetAttribute('result')
        if ($outcome -cnotin @('Passed', 'Failed', 'Skipped', 'Inconclusive')) {
            throw "Unity EditMode results contain an unknown NUnit case outcome."
        }
        $observed[$outcome]++
        if ($outcome -ceq 'Skipped' -and $case.GetAttribute('label') -ceq 'Ignored') {
            $hasIgnoredCase = $true
        }
    }
    foreach ($attribute in @('passed', 'failed', 'skipped', 'inconclusive')) {
        if ($summary[$attribute] -ne $observed[$attribute]) {
            throw "Unity EditMode summary differs from the actual NUnit cases."
        }
    }
    $result = $testRun.GetAttribute('result')
    # Optional ignored cases can label the whole run Skipped:Ignored.
    if (($result -cne 'Passed' -and -not ($result -ceq 'Skipped:Ignored' -and $hasIgnoredCase)) -or
        $summary.passed -eq 0 -or $summary.failed -ne 0 -or $summary.inconclusive -ne 0) {
        throw "Unity EditMode results did not contain passing tests without failures or inconclusive cases (result '$result')."
    }
    Write-Host "EditMode result: $result - total $($summary.total), passed $($summary.passed), failed $($summary.failed), skipped $($summary.skipped), inconclusive $($summary.inconclusive)"
}

function Invoke-DeveloperDoctor {
    Write-Host 'TeamForge Developer Doctor'
    Write-Host '--------------------------'
    Write-Check ([bool]$Node) 'Node' $(if ($Node) { (& node --version).Trim() } else { 'missing' })
    Write-Check ([bool]$Npm) 'npm' $(if ($Npm) { (& $Npm.Source --version).Trim() } else { 'missing' })
    Write-Check (Test-Path (Join-Path $Root 'server\package.json')) 'Coordinator' 'server/package.json'
    Write-Check (Test-Path (Join-Path $Root 'project-peer\package.json')) 'Project Peer' 'project-peer/package.json'
    Write-Check (Test-Path (Join-Path $Root 'unity-package\com.eunsung.teamforge\package.json')) 'Unity package' 'com.eunsung.teamforge'
    Write-Check (Test-Path (Join-Path $Root 'scripts\validate-public-source.mjs')) 'Source validator' 'scripts/validate-public-source.mjs'
    Write-Check (Test-Path (Join-Path $Root 'scripts\validate-repository.mjs')) 'Release validator' 'scripts/validate-repository.mjs'
    Write-Host ''
    Write-Host 'Common commands:'
    Write-Host "  & '$PSCommandPath' dev"
    Write-Host "  & '$PSCommandPath' verify"
    Write-Host "  & '$PSCommandPath' unity-test"
    Write-Host ''
    Write-Host 'Staged release candidate only:'
    Write-Host "  & '$PSCommandPath' verify-release"
}

function Start-TeamForgeServer {
    Ensure-Dependencies
    if ($Lan) {
        Ensure-LanToken
        $env:TEAMFORGE_HOST = '0.0.0.0'
        Write-Host 'Starting TeamForge for LAN access with authentication enabled.'
    } else {
        $env:TEAMFORGE_HOST = '127.0.0.1'
        Write-Host 'Starting TeamForge on this PC only (127.0.0.1:5080).'
        if ([string]::IsNullOrWhiteSpace($env:TEAMFORGE_AUTH_TOKEN)) {
            Write-Host 'Authentication is intentionally omitted for loopback-only development.'
        }
    }
    & $Npm.Source --prefix (Join-Path $Root 'server') start
    exit $LASTEXITCODE
}

function Invoke-NodeRegressionSuites {
    Ensure-Dependencies
    Write-Host 'Running Server regression suite...'
    & $Npm.Source --prefix (Join-Path $Root 'server') test
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    Write-Host 'Running Project Peer regression suite...'
    & $Npm.Source --prefix (Join-Path $Root 'project-peer') test
    exit $LASTEXITCODE
}

switch ($Command) {
    'doctor' {
        Invoke-DeveloperDoctor
    }
    'install' {
        Assert-Tooling
        & $Npm.Source --prefix (Join-Path $Root 'server') ci --ignore-scripts --workspaces=false
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        & $Npm.Source --prefix (Join-Path $Root 'project-peer') ci --ignore-scripts --workspaces=false
        exit $LASTEXITCODE
    }
    'server' {
        Start-TeamForgeServer
    }
    'dev' {
        Invoke-DeveloperDoctor
        Write-Host ''
        Start-TeamForgeServer
    }
    'test' {
        Ensure-Dependencies
        & $Npm.Source --prefix $Root test
        exit $LASTEXITCODE
    }
    'smoke' {
        Ensure-Dependencies
        & $Npm.Source --prefix $Root run smoke
        exit $LASTEXITCODE
    }
    'verify' {
        Assert-Tooling
        Write-Host 'Running public-source validator...'
        & node (Join-Path $Root 'scripts\validate-public-source.mjs')
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        Invoke-NodeRegressionSuites
    }
    'verify-release' {
        Assert-Tooling
        Write-Host 'Running staged release-candidate validator...'
        & node (Join-Path $Root 'scripts\validate-repository.mjs')
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        Invoke-NodeRegressionSuites
    }
    'unity-test' {
        Invoke-UnityEditModeTests
    }
}
