$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
Add-Type -Path @(
    (Join-Path $PSScriptRoot 'BoundedArchiveRead.cs'),
    (Join-Path $PSScriptRoot 'BoundedArchiveReadTests.cs')
)
[TeamForge.ReleaseValidation.BoundedArchiveReadTests]::Run()
Write-Output 'PASS bounded archive stream reader'
# Exercise the same PowerShell wrappers used by both release verifiers.
. (Join-Path $PSScriptRoot 'bounded-archive-read.ps1')
$memory = [System.IO.MemoryStream]::new()
try {
    $writer = [System.IO.Compression.ZipArchive]::new($memory, [System.IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        $entry = $writer.CreateEntry('fixture.json')
        $bytes = [System.Text.Encoding]::UTF8.GetBytes('{"schemaVersion":1}')
        $stream = $entry.Open()
        try { $stream.Write($bytes, 0, $bytes.Length) } finally { $stream.Dispose() }
        $null = $writer.CreateEntry('directory/')
    } finally { $writer.Dispose() }
    $memory.Position = 0
    $zip = [System.IO.Compression.ZipArchive]::new($memory, [System.IO.Compression.ZipArchiveMode]::Read, $true)
    try {
        $entry = $zip.GetEntry('fixture.json')
        if ((Read-ZipJson $entry $bytes.Length 'fixture').schemaVersion -ne 1) { throw 'Unexpected JSON.' }
        $expected = [Convert]::ToHexString([System.Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
        if ((Get-BoundedEntrySha256 $entry $bytes.Length) -cne $expected) { throw 'Unexpected hash.' }
        Assert-EmptyZipDirectory ($zip.GetEntry('directory/'))
        $rejected = $false
        try { Read-ZipJson $entry ($bytes.Length - 1) 'fixture' | Out-Null }
        catch { $rejected = $_.Exception.Message -like '*too large*' }
        if (-not $rejected) { throw 'Expected JSON size rejection.' }
    } finally { $zip.Dispose() }
} finally { $memory.Dispose() }
Write-Output 'PASS PowerShell archive reader wrappers'
