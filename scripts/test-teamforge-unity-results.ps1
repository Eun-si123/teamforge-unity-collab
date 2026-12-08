param([string[]]$NUnitArtifacts = @())
$ErrorActionPreference = 'Stop'
$tokens = $errors = $null
$source = Join-Path $PSScriptRoot 'teamforge.ps1'
$ast = [System.Management.Automation.Language.Parser]::ParseFile($source, [ref]$tokens, [ref]$errors)
if ($errors.Count -ne 0) { throw "The TeamForge PowerShell entrypoint did not parse: $errors" }
# Load only the two functions, not the developer command dispatcher.
foreach ($name in @('Invoke-UnityEditModeTests', 'Assert-UnityEditModeResult')) {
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
# Simulate only the Editor process. The actual command must clear the previous
# evidence and validate the freshly produced XML.
function Resolve-UnityProjectPath { return $Root }
function Resolve-UnityEditorPath($Project) { return 'fixture-editor' }
function Start-Process($FilePath, $ArgumentList, [switch]$PassThru, $WindowStyle) {
    $resultsArg = [array]::IndexOf($ArgumentList, '-testResults')
    if ($resultsArg -lt 0) { throw 'Missing results argument' }
    $resultsPath = $ArgumentList[$resultsArg + 1].Trim('"')
    if (Test-Path -LiteralPath $resultsPath) { throw 'Old results were not removed' }
    Copy-Item -LiteralPath $fixture -Destination $resultsPath
    $process = [pscustomobject]@{ ExitCode = 0 }
    $process | Add-Member ScriptMethod WaitForExit {}
    $process | Add-Member ScriptMethod Dispose {}
    return $process
}
try {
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
    Set-Content -LiteralPath (Join-Path $resultsDir 'unity-editmode-results.xml') -Value $ignoredOnly
    Set-Content -LiteralPath $fixture -Value $ignored
    Invoke-UnityEditModeTests
    Write-Host 'PASS fresh evidence through the actual entrypoint'
    foreach ($artifact in $NUnitArtifacts) { Assert-UnityEditModeResult $artifact }
} finally {
    Remove-Item -LiteralPath $Root -Recurse -Force
}
