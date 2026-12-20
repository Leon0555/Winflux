# PowerShell 7, repository root. No installation, driver loading or service access.
[CmdletBinding()]
param([switch]$Offline)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/../..").Path
if((Get-Location).Path -ne $root){throw 'Run from the project root'}
$env:DOTNET_ROOT=if(Test-Path .tools/dotnet/dotnet.exe){(Resolve-Path .tools/dotnet).Path}else{Split-Path (Get-Command dotnet.exe -ErrorAction Stop).Source}
$dotnet=Join-Path $env:DOTNET_ROOT 'dotnet.exe'
$env:DOTNET_CLI_HOME=(New-Item -ItemType Directory -Force -Path .tools/dotnet-home).FullName
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$env:DOTNET_NOLOGO='1'
$desktopRoot=Join-Path $root 'src/Winflux.Desktop'
$argsNet=@('--locked-mode','-p:NuGetAudit=false','--nologo')
$argsJs=@('install','--frozen-lockfile','--ignore-scripts')
if($Offline){
    $argsNet+=@('--source',(Resolve-Path .tools/nuget-feed).Path)
    $argsJs+='--offline'
}
& $dotnet restore src/AppRoute.Service/AppRoute.Service.csproj @argsNet --packages "$env:DOTNET_CLI_HOME/.nuget/packages"
if($LASTEXITCODE){throw 'Service restore failed'}
& $dotnet restore "$desktopRoot/host/Winflux.Desktop.csproj" @argsNet -p:WinfluxInstalled=true --packages "$desktopRoot/.cache/nuget"
if($LASTEXITCODE){throw 'Desktop restore failed'}
Push-Location "$desktopRoot/frontend"
try{
    & pnpm.cmd @argsJs
    if($LASTEXITCODE){throw 'Frontend restore failed'}
}finally{Pop-Location}
