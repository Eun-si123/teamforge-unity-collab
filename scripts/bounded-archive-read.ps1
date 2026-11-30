# Compile the shared, bounded stream reader once per PowerShell process.
if (-not ('TeamForge.ReleaseValidation.BoundedArchiveRead' -as [type])) {
    Add-Type -Path (Join-Path $PSScriptRoot 'BoundedArchiveRead.cs')
}

function Read-ZipJson([System.IO.Compression.ZipArchiveEntry]$Entry, [long]$MaximumBytes, [string]$Label) {
    if ($Entry.Length -gt $MaximumBytes) { throw "$Label is too large." }
    $stream = $Entry.Open()
    try {
        $text = [TeamForge.ReleaseValidation.BoundedArchiveRead]::ReadText($stream, $Entry.Length, $MaximumBytes)
        return ($text | ConvertFrom-Json)
    } finally { $stream.Dispose() }
}

function Get-BoundedEntrySha256([System.IO.Compression.ZipArchiveEntry]$Entry, [long]$MaximumBytes) {
    $stream = $Entry.Open()
    try {
        return [TeamForge.ReleaseValidation.BoundedArchiveRead]::Sha256($stream, $Entry.Length, $MaximumBytes)
    } finally { $stream.Dispose() }
}

function Assert-EmptyZipDirectory([System.IO.Compression.ZipArchiveEntry]$Entry) {
    if ($Entry.Length -ne 0) { throw "ZIP directory entry has data: $($Entry.FullName)" }
    $stream = $Entry.Open()
    try { [TeamForge.ReleaseValidation.BoundedArchiveRead]::VerifyEmpty($stream) }
    finally { $stream.Dispose() }
}
