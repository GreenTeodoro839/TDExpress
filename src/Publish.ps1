$ErrorActionPreference = 'Stop'

$toolDir = Split-Path -Parent $PSScriptRoot
$tempDir = (Get-Item -LiteralPath ([IO.Path]::GetTempPath())).FullName.TrimEnd('\')
$buildDir = (New-Item -ItemType Directory -Path (Join-Path $tempDir ('TDExpress-build-' + [Guid]::NewGuid().ToString('N')))).FullName
$releaseDir = Join-Path $buildDir 'release'
if (!$env:TDX_OBJ_ROOT) { $env:TDX_OBJ_ROOT = Join-Path $buildDir 'obj' }

try {
    foreach ($project in 'TDExpress\TDExpress.csproj', 'tdx\tdx.csproj') {
        dotnet publish (Join-Path $PSScriptRoot $project) -c Release --nologo -v q -p:DebugType=none -o $releaseDir
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }

    $exeNames = 'TDExpress.exe', 'tdx.exe'
    $releaseFiles = $exeNames | ForEach-Object { Join-Path $releaseDir $_ }
    $archive = Join-Path $buildDir 'TDExpress-net48.zip'
    Compress-Archive -LiteralPath $releaseFiles -DestinationPath $archive

    $exePaths = $exeNames | ForEach-Object { Join-Path $toolDir $_ }
    $running = Get-Process -Name TDExpress,tdx -ErrorAction SilentlyContinue | Where-Object { $_.Path -in $exePaths }
    if ($running) { throw 'Close TDExpress.exe and tdx.exe before updating this folder.' }

    Copy-Item -LiteralPath $releaseFiles -Destination $toolDir -Force
    Copy-Item -LiteralPath $archive -Destination $toolDir -Force
}
finally {
    if ((Split-Path -Parent $buildDir) -eq $tempDir) {
        Remove-Item -LiteralPath $buildDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
