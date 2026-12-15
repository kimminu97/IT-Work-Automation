param([string]$Package)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$names = @('SelectEmployee.sql','SelectAttendance.sql','SelectAccount.sql',
           'UpdateEmployee.sql','DeleteAttendance.sql','UpdateAccount.sql')
$expected = @{}
foreach ($name in $names) {
    $file = Join-Path $root "src/Retirement/Sql/$name"
    $expected[$name] = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
}
foreach ($output in @('src/bin/Release/net10.0','release')) {
    $folder = Join-Path $root $output
    $files = @(Get-ChildItem -LiteralPath $folder -Recurse -File -Filter '*.sql')
    if ($files.Count -ne 6) { throw "Unexpected SQL files in $output" }
    foreach ($name in $names) {
        $file = Join-Path $folder "Retirement/Sql/$name"
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $expected[$name]) {
            throw "Invalid file in $output - $name"
        }
    }
    Write-Output "PASS $output (six SQL files, matching SHA-256)"
}
if ($Package) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Package).Path)
    try {
        $entries = @($archive.Entries | Where-Object { $_.Name -like '*.sql' })
        if ($entries.Count -ne 6) { throw 'Unexpected SQL files in ZIP' }
        foreach ($name in $names) {
            $entry = $entries | Where-Object { $_.FullName.Replace('\','/') -eq "release/Retirement/Sql/$name" }
            $stream = $entry.Open()
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                $digest = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','')
                if ($digest -ne $expected[$name]) { throw "Invalid ZIP entry - $name" }
            } finally { $stream.Dispose(); $sha.Dispose() }
        }
        Write-Output 'PASS Windows ZIP (six SQL files, matching SHA-256)'
    } finally { $archive.Dispose() }
}
