param(
    [ValidateSet('win-x64', 'win-arm64')][string]$Runtime = 'win-x64',
    [string]$Output = 'dist',
    # Also create the update package for GitHub Releases: SC.ScriptForge-<version>-<runtime>.zip and .sha256.
    [switch]$Package
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$localSdk = Join-Path $projectRoot '.tools\dotnet\dotnet.exe'
$sdk = if (Test-Path -LiteralPath $localSdk) { $localSdk } else { 'dotnet' }
# Works in Windows PowerShell 5.1 and PowerShell 7 (the two-argument GetFullPath exists only in .NET Core).
$publishPath = [IO.Path]::GetFullPath($(if ([IO.Path]::IsPathRooted($Output)) { $Output } else { Join-Path $projectRoot $Output }))
if ($publishPath.StartsWith((Join-Path $projectRoot 'Data') + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or $publishPath -eq (Join-Path $projectRoot 'Data')) {
    throw 'Выберите папку публикации вне пользовательской Data.'
}
function Invoke-Publish([string]$Destination) {
    & $sdk publish (Join-Path $projectRoot 'SC.ScriptForge.csproj') -c Release -r $Runtime --self-contained true -m:1 -p:UseSharedCompilation=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishTrimmed=false -p:PublishAot=false -p:DebugType=None -p:DebugSymbols=false -o $Destination
    if ($LASTEXITCODE -ne 0) { throw 'Сборка не выполнена.' }
}
Invoke-Publish $publishPath
# Initialize a library only when no Data folder exists. Updates never overwrite user data.
$sourceData = Join-Path $projectRoot 'Data'
$targetData = Join-Path $publishPath 'Data'
if ((Test-Path -LiteralPath $sourceData) -and -not (Test-Path -LiteralPath $targetData)) { Copy-Item -LiteralPath $sourceData -Destination $targetData -Recurse }
Write-Output "Готово: $(Join-Path $publishPath 'SC.ScriptForge.exe')"

if ($Package) {
    $version = ([xml](Get-Content -LiteralPath (Join-Path $projectRoot 'SC.ScriptForge.csproj') -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    if (-not $version) { throw 'В SC.ScriptForge.csproj не задана Version.' }
    $releaseRoot = Join-Path $projectRoot 'artifacts\release'
    # A clean publication: the update package contains only application files, never Data, AI or older EXE files.
    $staging = Join-Path $releaseRoot "staging-$Runtime"
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    Invoke-Publish $staging
    foreach ($userFolder in 'Data', 'AI') {
        $path = Join-Path $staging $userFolder
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path -Recurse -Force }
    }
    if (-not (Test-Path -LiteralPath (Join-Path $staging 'SC.ScriptForge.exe'))) { throw 'В публикации нет SC.ScriptForge.exe.' }
    $zip = Join-Path $releaseRoot "SC.ScriptForge-$version-$Runtime.zip"
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip -Force }
    Compress-Archive -Path (Join-Path $staging '*') -DestinationPath $zip -CompressionLevel Optimal
    $hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText("$zip.sha256", "$hash  $([IO.Path]::GetFileName($zip))`n")
    Remove-Item -LiteralPath $staging -Recurse -Force
    Write-Output "Пакет обновления: $zip"
    Write-Output "SHA256: $hash"
}
