# Offline only. Compile the installer sources with a separate test entry point.
# -InstalledAssets also verifies an existing frontend/dist-installed directory.
[CmdletBinding()]
param([switch]$InstalledAssets)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$setup = Join-Path $root 'integration/Winflux.Setup'
$out = New-Item -ItemType Directory -Path "$root/artifacts/Winflux.Setup.Tests/$([guid]::NewGuid().ToString('N'))"
$exe = "$out\UiPayloadChecks.exe"
$framework = Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319'
$sources = @(Get-ChildItem -LiteralPath $setup -File -Filter '*.cs' | ForEach-Object FullName)
$sources += @("$root\src\AppRoute.Contracts\InstallLocation.cs", "$root\packaging\setup\SetupHandoffProbe.cs",
    "$PSScriptRoot\UiPayloadChecks.cs")
$refs = @('System.ServiceProcess','System.Windows.Forms','System.Drawing','System.Web.Extensions','Microsoft.CSharp',
    'System.Xaml','System.IO.Compression',"$framework\WPF\WindowsBase","$framework\WPF\PresentationCore",
    "$framework\WPF\PresentationFramework") | ForEach-Object { "/reference:$_.dll" }
& "$framework\csc.exe" /nologo /platform:x64 /target:exe /warnaserror+ /codepage:65001 '/define:WINFLUX_SETUP;WINFLUX_ASTRYX;WINFLUX_PACKAGE_TEST' `
    /main:Winflux.Setup.UiPayloadChecks "/out:$exe" @refs @sources
if ($LASTEXITCODE) { throw 'Setup test compilation failed' }
$files = @()
if ($InstalledAssets) {
    . "$setup/UiPackage.ps1"
    $source = "$root/src/Winflux.Desktop/frontend/dist-installed"
    $archive = "$out/UI.zip"
    $index = "$out/AppRoute.Desktop.UI.sha256"
    $release = (Get-Content -LiteralPath "$setup/Release.txt" -Raw).Trim()
    $version = (Get-Content -LiteralPath "$setup/Version.txt" -Raw).Trim()
    New-UiPackage -Source $source -Archive $archive -Index $index -Release $release -Version $version
    $files = @($index, (Get-FileHash -LiteralPath $index).Hash, $archive, (Get-FileHash -LiteralPath $archive).Hash)
}
& $exe @files
if ($LASTEXITCODE) { throw 'Setup tests failed' }
