param([string[]]$NUnitArtifacts = @())
$ErrorActionPreference = 'Stop'
$tokens = $errors = $null
$source = Join-Path $PSScriptRoot 'teamforge.ps1'
$ast = [System.Management.Automation.Language.Parser]::ParseFile($source, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw "The TeamForge PowerShell entrypoint did not parse: $errors" }
# Load only the fixture targets, not the developer command dispatcher.
foreach ($name in @('Invoke-UnityEditModeTests', 'Assert-UnityEditModeResult', 'Resolve-UnityEditorPath')) {
    $function = $ast.Find({
        param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq $name
    }, $false)
    if (-not $function) { throw "Missing function $name" }
    . ([scriptblock]::Create($function.Extent.Text))
}
$Root = Join-Path ([IO.Path]::GetTempPath()) ("teamforge-unity-results-" + [guid]::NewGuid())
New-Item -ItemType Directory -Path $Root | Out-Null
$fixture = Join-Path $Root 'fixture.xml'
$passing = '<test-run result="Passed" total="1" passed="1" failed="0" skipped="0" inconclusive="0"><test-suite><test-case result="Passed"/></test-suite></test-run>'
$ignored = $passing.Replace('result="Passed" total="1"', 'result="Skipped:Ignored" total="2"').Replace('skipped="0"', 'skipped="1"').Replace('</test-suite>', '<test-case result="Skipped" label="Ignored"/></test-suite>')
$ignoredOnly = $ignored.Replace('total="2" passed="1"', 'total="1" passed="0"').Replace('<test-case result="Passed"/>', '')
$cases = @(
    @{ Name = 'passing nested case'; Xml = $passing; Ok = $true }
    @{ Name = 'Unity ignored summary'; Xml = $ignored; Ok = $true }
    @{ Name = 'summary without cases'; Xml = $passing.Replace('<test-case result="Passed"/>', ''); Error = 'summary differs' }
    @{ Name = 'contradictory case'; Xml = $passing.Replace('<test-case result="Passed"/>', '<test-case result="Failed"/>'); Error = 'summary differs' }
    @{ Name = 'only ignored'; Xml = $ignoredOnly; Error = 'did not contain passing' }
    @{ Name = 'unexplained ignored summary'; Xml = $ignored.Replace(' label="Ignored"', ''); Error = 'did not contain passing' }
    @{ Name = 'inconclusive case'; Xml = $passing.Replace('total="1"','total="2"').Replace('inconclusive="0"', 'inconclusive="1"').Replace('</test-suite>','<test-case result="Inconclusive"/></test-suite>'); Error = 'did not contain passing' }
    @{ Name = 'nondecimal count'; Xml = $passing.Replace('passed="1"', 'passed="+1"'); Error = "invalid or missing 'passed'" }
    @{ Name = 'unknown case outcome'; Xml = $passing.Replace('<test-case result="Passed"/>', '<test-case result="passed"/>'); Error = 'unknown NUnit case outcome' }
    @{ Name = 'wrong element root'; Xml = $passing.Replace('test-run', 'results'); Error = 'valid test-run root' }
)
# Simulate only the Editor process. The actual command must validate only
# its own newly created XML and preserve other invocations' evidence.
function Resolve-UnityProjectPath { return $Root }
$fixtureExitCode = 0
$writeFixtureResults = $true
$overlapWithPassingEditor = $false
$runResults = [System.Collections.Generic.List[string]]::new()
$runLogs = [System.Collections.Generic.List[string]]::new()
function Start-Process($FilePath, $ArgumentList, [switch]$PassThru, $WindowStyle) {
    $resultsArg = [array]::IndexOf($ArgumentList, '-testResults')
    $logArg = [array]::IndexOf($ArgumentList, '-logFile')
    if ($resultsArg -lt 0 -or $logArg -lt 0) { throw 'Missing results or log argument' }
    $resultsPath = $ArgumentList[$resultsArg + 1].Trim('"')
    $logPath = $ArgumentList[$logArg + 1].Trim('"')
    $runResults.Add($resultsPath)
    $runLogs.Add($logPath)
    if (Test-Path -LiteralPath $resultsPath) { throw 'This invocation did not get an empty output path' }
    if ($overlapWithPassingEditor) {
        # Simulate invocation B producing passing evidence after A has started,
        # but before A finishes with exit 0 and no NUnit file of its own.
        $script:overlapWithPassingEditor = $false
        $script:writeFixtureResults = $true
        Invoke-UnityEditModeTests
        $script:writeFixtureResults = $false
    }
    if ($writeFixtureResults) {
        Copy-Item -LiteralPath $fixture -Destination $resultsPath
    }
    Set-Content -LiteralPath $logPath -Value 'this fixture Editor log'
    $process = [pscustomobject]@{ ExitCode = $fixtureExitCode }
    $process | Add-Member ScriptMethod WaitForExit {}
    $process | Add-Member ScriptMethod Dispose {}
    return $process
}
try {
    $oldProgramFiles = $env:ProgramFiles
    $oldEditor = $env:UNITY_EDITOR
    try {
        $env:ProgramFiles = Join-Path $Root 'Program Files'
        $settings = Join-Path $Root 'ProjectSettings'
        $installed = Join-Path $env:ProgramFiles 'Unity\Hub\Editor\6000.3.28f1\Editor\Unity.exe'
        New-Item -ItemType Directory -Force -Path $settings, (Split-Path -Parent $installed) | Out-Null
        Set-Content -LiteralPath (Join-Path $settings 'ProjectVersion.txt') -Value 'm_EditorVersion: 6000.3.28f1'
        Set-Content -LiteralPath $installed -Value 'fixture installed editor (not run)'
        $literal = Join-Path $Root 'Unity [preview].exe'
        Set-Content -LiteralPath $literal -Value 'fixture override (not run)'

        $UnityEditorPath = ''
        $env:UNITY_EDITOR = $null
        if ((Resolve-UnityEditorPath $Root) -cne $installed) { throw 'Unset override must use the installed Editor' }
        $env:UNITY_EDITOR = $literal
        if ((Resolve-UnityEditorPath $Root) -cne $literal) { throw 'Environment override must select the literal file' }
        $env:UNITY_EDITOR = Join-Path $Root 'missing.exe'
        $UnityEditorPath = $literal
        if ((Resolve-UnityEditorPath $Root) -cne $literal) { throw 'Explicit argument must take precedence over the environment' }

        foreach ($overrideSource in @('argument', 'environment')) {
            foreach ($invalid in @((Join-Path $Root 'missing.exe'), $settings, (Join-Path $Root 'Unity*.exe'))) {
                $UnityEditorPath = ''
                $env:UNITY_EDITOR = $installed
                if ($overrideSource -eq 'argument') { $UnityEditorPath = $invalid } else { $env:UNITY_EDITOR = $invalid }
                $failure = $null
                try { Resolve-UnityEditorPath $Root | Out-Null } catch { $failure = $_.Exception.Message }
                if ($failure -notlike '*override is not an existing file*') {
                    throw "Invalid $overrideSource override must fail before discovery: $invalid ($failure)"
                }
            }
        }
        Write-Host 'PASS literal Unity Editor overrides and automatic Hub discovery'
    } finally {
        $env:UNITY_EDITOR = $oldEditor
        $env:ProgramFiles = $oldProgramFiles
    }

    function Resolve-UnityEditorPath($Project) { return 'fixture-editor' }
    foreach ($case in $cases) {
        Set-Content -LiteralPath $fixture -Value $case.Xml -Encoding UTF8
        $failure = $null
        try { Assert-UnityEditModeResult $fixture } catch { $failure = $_.Exception.Message }
        if (($case.Ok -and $failure) -or (-not $case.Ok -and $failure -notlike "*$($case.Error)*")) {
            throw "Unexpected result for $($case.Name): $failure"
        }
        Write-Host "PASS $($case.Name)"
    }
    $resultsDir = Join-Path $Root 'test-results'
    New-Item -ItemType Directory -Path $resultsDir | Out-Null
    $legacyResultsPath = Join-Path $resultsDir 'unity-editmode-results.xml'
    Set-Content -LiteralPath $legacyResultsPath -Value $ignoredOnly
    Set-Content -LiteralPath $fixture -Value $ignored
    Invoke-UnityEditModeTests
    $firstResults = $runResults[0]
    if ($firstResults -eq $legacyResultsPath -or
        (Get-Content -LiteralPath $legacyResultsPath -Raw).Trim() -cne $ignoredOnly -or
        (Get-Content -LiteralPath $firstResults -Raw).Trim() -cne $ignored) {
        throw 'Fresh evidence must not replace an earlier result file'
    }
    Write-Host 'PASS fresh evidence through the actual entrypoint without modifying old evidence'
    Set-Content -LiteralPath $fixture -Value $passing
    $fixtureExitCode = 13
    $failure = $null
    try { Invoke-UnityEditModeTests } catch { $failure = $_.Exception.Message }
    if ($failure -notlike '*exit code 13*' -or
        (Get-Content -LiteralPath $runResults[1] -Raw).Trim() -cne $passing -or
        (-not (Test-Path -LiteralPath $runLogs[1] -PathType Leaf))) {
        throw "A fresh passing XML must not mask Editor failure: $failure"
    }
    Write-Host 'PASS Editor exit failure despite fresh passing evidence'

    $fixtureExitCode = 0
    $writeFixtureResults = $false
    $failure = $null
    try { Invoke-UnityEditModeTests } catch { $failure = $_.Exception.Message }
    if ($failure -notlike '*without producing EditMode results*' -or
        (Test-Path -LiteralPath $runResults[2])) {
        throw "Stale passing XML must not mask missing fresh evidence: $failure"
    }
    Write-Host 'PASS missing fresh evidence despite an earlier passing file'

    $overlapWithPassingEditor = $true
    $failure = $null
    try { Invoke-UnityEditModeTests } catch { $failure = $_.Exception.Message }
    if ($failure -notlike '*without producing EditMode results*' -or
        (Test-Path -LiteralPath $runResults[3]) -or
        (-not (Test-Path -LiteralPath $runResults[4] -PathType Leaf)) -or
        (-not (Test-Path -LiteralPath $runLogs[3] -PathType Leaf)) -or
        (-not (Test-Path -LiteralPath $runLogs[4] -PathType Leaf)) -or
        $runLogs[3] -eq $runLogs[4]) {
        throw "A concurrent passing Editor must not satisfy a run without its own evidence: $failure"
    }
    Write-Host 'PASS overlapping invocations cannot share passing evidence or logs'

    foreach ($artifact in $NUnitArtifacts) { Assert-UnityEditModeResult $artifact }
} finally {
    Remove-Item -LiteralPath $Root -Recurse -Force
}
