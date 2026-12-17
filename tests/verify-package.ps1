param([string]$Package)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$names = @('SelectEmployee.sql','SelectAttendance.sql','SelectAccount.sql',
           'UpdateEmployee.sql','DeleteAttendance.sql','UpdateAccount.sql')
$names = @($names | ForEach-Object { "Retirement/Sql/$_" })
$names += @('Infrastructure/SqlServer/Identity.sql','Infrastructure/SqlServer/Schema.sql')
$libs = @('System.Security.Cryptography.ProtectedData.dll','Microsoft.Data.SqlClient.dll','runtimes/win/lib/net9.0/Microsoft.Data.SqlClient.dll',
          'runtimes/win-x64/native/Microsoft.Data.SqlClient.SNI.dll')
$expected = @{}
foreach ($name in $names) {
    $file = Join-Path $root "src/$name"
    $expected[$name] = (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash
}
foreach ($output in @('src/bin/Release/net10.0','release')) {
    $folder = Join-Path $root $output
    if ((Get-ChildItem -LiteralPath $folder -Recurse -File | Where-Object Name -Match '^(OperationsLab\.Changes|Phase4(?:Sql)?Test|history\.db)') -or
        (Select-String -LiteralPath (Join-Path $folder 'OperationsLab.deps.json') -SimpleMatch 'OperationsLab.Changes')) {
        throw "Change engine in web output $output"
    }
    $files = @(Get-ChildItem -LiteralPath $folder -Recurse -File -Filter '*.sql')
    if ($files.Count -ne 8) { throw "Unexpected SQL files in $output" }
    foreach ($lib in $libs) {
        if (!(Test-Path -LiteralPath (Join-Path $folder $lib))) { throw "Missing $lib in $output" }
    }
    foreach ($name in $names) {
        $file = Join-Path $folder $name
        if ((Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash -ne $expected[$name]) {
            throw "Invalid file in $output - $name"
        }
    }
    Write-Output "PASS $output (8 matching SQL files and SqlClient runtime)"
}
if ($Package) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Package).Path)
    try {
        if ($archive.Entries | Where-Object { $_.Name -match '^(OperationsLab\.Changes|Phase4(?:Sql)?Test|history\.db)' }) { throw 'Test files or history in ZIP' }
        $blocked = @($archive.Entries | Where-Object { $_.FullName -match '(^|[\\/])(connection\.dat.*|users\.json.*|security\.jsonl.*|users\.lock|appsettings.*\.json|tests|\.local|Original\.sql|OperationsLab\.Tests.*)$' })
        if ($blocked.Count) { throw 'Unexpected account, test or configuration files' }
        foreach ($asset in 'local.html','local.js','login.html','login.js','accounts.js','app.js','settings.js','ui.js','index.html','style.css') {
            if (!($archive.Entries | Where-Object { $_.FullName.Replace('\','/') -eq "release/wwwroot/$asset" })) {
                throw "Missing asset - $asset"
            }
        }
        $entries = @($archive.Entries | Where-Object { $_.Name -like '*.sql' })
        if ($entries.Count -ne 8) { throw 'Unexpected SQL files in ZIP' }
        foreach ($lib in $libs) {
            if (!($archive.Entries | Where-Object { $_.FullName.Replace('\','/') -eq "release/$lib" -and $_.Length -gt 0 })) {
                throw "Missing library in ZIP - $lib"
            }
        }
        foreach ($name in $names) {
            $entry = $entries | Where-Object { $_.FullName.Replace('\','/') -eq "release/$name" }
            $stream = $entry.Open()
            $sha = [Security.Cryptography.SHA256]::Create()
            try {
                $digest = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','')
                if ($digest -ne $expected[$name]) { throw "Invalid ZIP entry - $name" }
            } finally { $stream.Dispose(); $sha.Dispose() }
        }
        Write-Output 'PASS Windows ZIP (8 matching SQL files and SqlClient runtime)'
    } finally { $archive.Dispose() }
}
