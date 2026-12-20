# PowerShell 7 on Windows. Only run named checks with temporary stores and local fixtures.
# Never launch the service, an installer or the general acceptance runner from this script.
[CmdletBinding()]
param([switch]$NoRestore)

$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
Push-Location -LiteralPath $root
try {
    $dotnet = if (Test-Path '.tools/dotnet/dotnet.exe') {
        (Resolve-Path '.tools/dotnet/dotnet.exe').Path
    } else {
        (Get-Command dotnet.exe -ErrorAction Stop).Source
    }
    $project = 'tests/AppRoute.Service.Tests/AppRoute.Service.Tests.csproj'
    $output = 'tests/AppRoute.Service.Tests/bin/Release/net10.0-windows'
    $options = @('-c', 'Release', '--nologo', '-m:1', '-p:WinfluxAttributed=true', '-p:AstryxChecks=true')
    if ($NoRestore) { $options += '--no-restore' }
    & $dotnet build $project @options
    if ($LASTEXITCODE) { throw 'Could not build the routing checks.' }

    $groups = @(
        'windivert-address', 'astryx-editor', 'proxy-login',
        'daily-foundation', 'daily-attributed-first-install', 'daily-attributed-runtime',
        'daily-attributed-apply', 'daily-attributed-relay', 'daily-stop-signal',
        'daily-recent-connections-logic', 'daily-publication-reclamation', 'daily-request-capacity'
    )
    foreach ($group in $groups) {
        $result = & $dotnet "$output/AppRoute.Service.Tests.dll" "--$group-only"
        if ($LASTEXITCODE -or !($result -match '^PASS')) {
            $result | Write-Output
            throw "Check failed or returned no proof: $group"
        }
        Write-Output "PASS $group"
    }

    & "$PSScriptRoot/Winflux.Network/CheckEntry.ps1" -Directory $output
    & "$PSScriptRoot/Winflux.Network/CheckProtocolPlan.ps1" -ServiceDll "$output/AppRoute.Service.dll"
} finally {
    Pop-Location
}