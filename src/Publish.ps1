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

    $libDir = (New-Item -ItemType Directory -Path (Join-Path $releaseDir 'lib')).FullName
    Get-ChildItem -LiteralPath $releaseDir -File -Filter '*.dll' | Move-Item -Destination $libDir
    Move-Item -LiteralPath (Join-Path $releaseDir 'dotnet-NOTICES.txt') -Destination $libDir
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'ThirdPartyLicenses.txt') -Destination $libDir
    $releaseItems = Get-ChildItem -LiteralPath $releaseDir
    Copy-Item -LiteralPath (Join-Path $toolDir '使用说明.md') -Destination $releaseDir

    $archive = Join-Path $buildDir 'TDExpress-net48.zip'
    Compress-Archive -Path (Join-Path $releaseDir '*') -DestinationPath $archive

    $exePaths = 'TDExpress.exe', 'tdx.exe' | ForEach-Object { Join-Path $toolDir $_ }
    $running = Get-Process -Name TDExpress,tdx -ErrorAction SilentlyContinue | Where-Object { $_.Path -in $exePaths }
    if ($running) { throw 'Close TDExpress.exe and tdx.exe before updating this folder.' }

    foreach ($item in $releaseItems) {
        Copy-Item -LiteralPath $item.FullName -Destination $toolDir -Recurse -Force
    }
    Copy-Item -LiteralPath $archive -Destination $toolDir -Force
}
finally {
    if ((Split-Path -Parent $buildDir) -eq $tempDir) {
        Remove-Item -LiteralPath $buildDir -Recurse -Force -ErrorAction SilentlyContinue
    }
}
