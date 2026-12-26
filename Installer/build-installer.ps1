param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'KouMusic\KouMusic.csproj'
$publish = Join-Path $root 'artifacts\publish'
$dist = Join-Path $root 'dist'
$msi = Join-Path $dist 'KouMusic-1.4.0-x64.msi'

if (-not $SkipTests) {
    dotnet test (Join-Path $root 'KouMusic.Tests\KouMusic.Tests.csproj') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
}

if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
New-Item -ItemType Directory -Path $publish, $dist -Force | Out-Null

dotnet publish $project -c Release -r win-x64 --self-contained true -o $publish `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:IncludeAllContentForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=None `
    -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

Copy-Item (Join-Path $root 'KouMusic\Tools') (Join-Path $publish 'Tools') -Recurse -Force

Push-Location $PSScriptRoot
try {
    wix build Product.wxs -arch x64 -ext WixToolset.UI.wixext -d "PublishDir=$publish" -b $publish -pdbtype none -out $msi
    if ($LASTEXITCODE -ne 0) { throw 'MSI build failed.' }
}
finally {
    Pop-Location
}

Get-Item $msi | Select-Object FullName, Length, LastWriteTime
