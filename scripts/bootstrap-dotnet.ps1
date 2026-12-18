[CmdletBinding()]
param(
    [string]$Version,
    [string]$InstallDir,
    [string]$CacheDir
)

$ErrorActionPreference = 'Stop'
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = Split-Path -Parent $scriptDir
if (-not $Version) {
    $globalJsonPath = Join-Path $repoRoot 'global.json'
    if (-not (Test-Path -LiteralPath $globalJsonPath)) { throw "SDK version is required because $globalJsonPath is missing." }
    $globalJson = Get-Content -LiteralPath $globalJsonPath -Raw | ConvertFrom-Json
    $Version = [string]$globalJson.sdk.version
}
if ($Version -notmatch '^\d+\.\d+\.\d+(?:[-+].*)?$') { throw "Invalid SDK version: $Version" }
if (-not $InstallDir) { $InstallDir = Join-Path $repoRoot '.tools/dotnet' }
if (-not $CacheDir) { $CacheDir = Join-Path $repoRoot '.cache/toolchain' }
$InstallDir = [System.IO.Path]::GetFullPath($InstallDir)
$CacheDir = [System.IO.Path]::GetFullPath($CacheDir)
$cacheRoot = Join-Path $repoRoot '.cache'
$channel = [regex]::Match($Version, '^\d+\.\d+').Value
$metadataUri = "https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/$channel/releases.json"
New-Item -ItemType Directory -Force -Path $InstallDir, $CacheDir, $cacheRoot | Out-Null

# Keep all first-run state, package downloads and temporary files inside this checkout.
$env:DOTNET_ROOT = $InstallDir
$env:DOTNET_ROOT_X64 = $InstallDir
$env:DOTNET_CLI_HOME = Join-Path $cacheRoot 'dotnet-home'
$env:NUGET_PACKAGES = Join-Path $cacheRoot 'nuget-packages'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $cacheRoot 'nuget-http'
$env:NUGET_SCRATCH = Join-Path $cacheRoot 'nuget-scratch'
$env:NUGET_PLUGINS_CACHE_PATH = Join-Path $cacheRoot 'nuget-plugins'
$env:TEMP = Join-Path $cacheRoot 'temp'
$env:TMP = $env:TEMP
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:DOTNET_MULTILEVEL_LOOKUP = '0'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = 'false'
$env:DOTNET_NOLOGO = '1'
$env:NUGET_XMLDOC_MODE = 'skip'
New-Item -ItemType Directory -Force -Path $env:DOTNET_CLI_HOME, $env:NUGET_PACKAGES, $env:NUGET_HTTP_CACHE_PATH, $env:NUGET_SCRATCH, $env:NUGET_PLUGINS_CACHE_PATH, $env:TEMP | Out-Null
$env:PATH = "$InstallDir;$env:PATH"

$metadata = Invoke-RestMethod -Uri $metadataUri -TimeoutSec 60
if ($metadata.'channel-version' -ne $channel) {
    throw "Unexpected .NET release channel metadata from $metadataUri"
}
$sdk = $metadata.releases | ForEach-Object { $_.sdks } | Where-Object { $_.version -eq $Version } | Select-Object -First 1
if (-not $sdk) { throw "SDK $Version was not found in Microsoft's official metadata." }
$asset = $sdk.files | Where-Object { $_.rid -eq 'win-x64' -and $_.name -eq 'dotnet-sdk-win-x64.zip' } | Select-Object -First 1
if (-not $asset -or $asset.url -notlike "https://builds.dotnet.microsoft.com/dotnet/Sdk/$Version/*" -or $asset.hash -notmatch '^[0-9a-fA-F]{128}$') {
    throw "Official metadata did not provide the expected win-x64 SDK archive and SHA512 for $Version."
}

$dotnet = Join-Path $InstallDir 'dotnet.exe'
$sdkDir = Join-Path (Join-Path $InstallDir 'sdk') $Version
$desktopPack = Join-Path (Join-Path $InstallDir 'packs/Microsoft.WindowsDesktop.App.Ref') $sdk.'runtime-version'
$sdkComplete = (Test-Path -LiteralPath $dotnet) -and (Test-Path -LiteralPath (Join-Path $sdkDir 'MSBuild.dll')) -and (Test-Path -LiteralPath $desktopPack)
$actualHash = $null
if (-not $sdkComplete) {
    $archive = Join-Path $CacheDir "dotnet-sdk-$Version-win-x64.zip"
    $legacyArchive = Join-Path $CacheDir 'dotnet-sdk-win-x64.zip'
    if (-not (Test-Path -LiteralPath $archive) -and (Test-Path -LiteralPath $legacyArchive)) { $archive = $legacyArchive }
    if (Test-Path -LiteralPath $archive) {
        $actualHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA512).Hash.ToLowerInvariant()
        if ($actualHash -ne $asset.hash.ToLowerInvariant()) {
            Remove-Item -LiteralPath $archive -Force
            $actualHash = $null
        }
    }
    if (-not $actualHash) {
        $archive = Join-Path $CacheDir "dotnet-sdk-$Version-win-x64.zip"
        $partial = "$archive.partial"
        try {
            $downloadUri = "https://dotnetcli.blob.core.windows.net/dotnet/Sdk/$Version/dotnet-sdk-$Version-win-x64.zip"
            Invoke-WebRequest -Uri $downloadUri -OutFile $partial -TimeoutSec 900
            $actualHash = (Get-FileHash -LiteralPath $partial -Algorithm SHA512).Hash.ToLowerInvariant()
            if ($actualHash -ne $asset.hash.ToLowerInvariant()) { throw "SHA512 mismatch: expected $($asset.hash), received $actualHash" }
            Move-Item -LiteralPath $partial -Destination $archive -Force
        } catch {
            Remove-Item -LiteralPath $partial -Force -ErrorAction SilentlyContinue
            throw
        }
    }
    Expand-Archive -LiteralPath $archive -DestinationPath $InstallDir -Force
}
if (-not (Test-Path -LiteralPath $dotnet) -or -not (Test-Path -LiteralPath (Join-Path $sdkDir 'MSBuild.dll')) -or -not (Test-Path -LiteralPath $desktopPack)) {
    throw "SDK $Version extraction is incomplete; expected the SDK and Windows Desktop targeting pack under $InstallDir."
}
& $dotnet --info
if ($LASTEXITCODE -ne 0) { throw "dotnet --info failed with exit code $LASTEXITCODE" }
Write-Output "Using .NET SDK $Version at $dotnet. Metadata SHA512: $($asset.hash); archive hash: $(if ($actualHash) { $actualHash } else { 'not needed; complete local SDK reused' })"
