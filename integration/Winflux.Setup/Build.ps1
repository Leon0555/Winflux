# Run from the workspace root with PowerShell 7, after locked restore.
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/../..").Path
if((Get-Location).Path -ne $root){throw 'Run from the project root'}
$env:DOTNET_ROOT=if(Test-Path .tools/dotnet/dotnet.exe){(Resolve-Path .tools/dotnet).Path}else{Split-Path (Get-Command dotnet.exe -ErrorAction Stop).Source}
$dotnet=Join-Path $env:DOTNET_ROOT 'dotnet.exe'
$env:DOTNET_CLI_HOME=(Resolve-Path .tools/dotnet-home).Path
$env:DOTNET_CLI_TELEMETRY_OPTOUT='1'
$version=(Get-Content -LiteralPath "$PSScriptRoot/Version.txt" -Raw).Trim()
$release=(Get-Content -LiteralPath "$PSScriptRoot/Release.txt" -Raw).Trim()
if($release -cnotmatch '^(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-rc\.(?:0|[1-9][0-9]*))?$'){throw 'Invalid release tag'}
foreach($number in ($release -split '\.|-rc')){if($number -and ![int]::TryParse($number,[ref]$null)){throw 'Invalid release number'}}
if($version -cnotmatch '^[0-9]{4}\.[0-9]{2}\.[0-9]{2}\.[0-9]+$'){throw 'Invalid Winflux release version'}
$o="artifacts/winflux-setup-$version"
$desktopRoot=Join-Path $root 'src/Winflux.Desktop'
$front=Join-Path $desktopRoot 'frontend'
. "$PSScriptRoot/UiPackage.ps1"
$driver='.tools/WinDivert/2.2.2/x64'
if((Get-AuthenticodeSignature "$driver/WinDivert64.sys").Status -ne 'Valid'){throw 'Driver signature not verified'}
$build=New-Item -ItemType Directory -Path "$o/$([guid]::NewGuid().ToString('N'))"
$desk="$build/desktop"
$svc="$build/service"
# The FN fixture used app-relative runtime lookup. Both product hosts must use machine .NET.
$common=@('-c','Release','--no-restore','-m:1','-p:NuGetAudit=false','--nologo',
    # Keep the pinned apphost resources identical in a Git checkout and in a source archive.
    '-p:IncludeSourceRevisionInInformationalVersion=false',
    '-p:DebugSymbols=false','-p:DebugType=None',"-p:PathMap=$root=/_/Winflux")
Push-Location $front
try{
    & pnpm.cmd run build:installed *> "$build/vite.log"
    if($LASTEXITCODE){Get-Content "$build/vite.log" -Tail 12;throw 'Frontend build failed'}
}finally{Pop-Location}
try{
    & $dotnet publish "$desktopRoot/host/Winflux.Desktop.csproj" @common -p:WinfluxInstalled=true -p:AppHostDotNetSearch=Global "-p:CustomAfterMicrosoftCommonTargets=$PSScriptRoot/FreshHost.targets" "-p:WinfluxHostFile=$build/desktop-host.exe" -o $desk
    if($LASTEXITCODE){throw 'Desktop publish failed'}
    # The apphost already embeds AppRoute.Desktop.dll. Only the user-facing file changes name.
    Rename-Item -LiteralPath "$desk/AppRoute.Desktop.exe" -NewName 'Winflux.exe'
    & $dotnet publish src/AppRoute.Service/AppRoute.Service.csproj @common -p:AppHostDotNetSearch=Global "-p:CustomAfterMicrosoftCommonTargets=$PSScriptRoot/FreshHost.targets" "-p:WinfluxHostFile=$build/service-host.exe" -p:WinfluxAttributed=true -o $svc
    if($LASTEXITCODE){throw 'Service publish failed'}
}finally{
    & $dotnet build src/AppRoute.Service/AppRoute.Service.csproj @common
    if($LASTEXITCODE){throw 'Default service build failed'}
}
& ./tests/Winflux.Network/CheckEntry.ps1 -Directory $svc
& ./tests/Winflux.Network/CheckProtocolPlan.ps1 -ServiceDll "$svc/AppRoute.Service.dll"
if((Get-FileHash "$desk/AppRoute.Contracts.dll").Hash -ne (Get-FileHash "$svc/AppRoute.Contracts.dll").Hash){throw 'Contract mismatch'}
$bundle=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes("$desk/AppRoute.Desktop.dll"))
$web=Join-Path $front 'dist-installed'
if ((Get-ChildItem -LiteralPath $desk -File -Recurse -Filter '*WebView2*') -or
    (Get-Content -LiteralPath "$desk/AppRoute.Desktop.deps.json" -Raw) -match 'WebView2') {
    throw 'Unexpected WebView2 dependency in installed desktop host'
}
$archive="$build/UI.zip"
New-UiPackage -Source $web -Archive $archive -Index "$desk/AppRoute.Desktop.UI.sha256" -Release $release -Version $version
$archiveHash=(Get-FileHash -LiteralPath $archive).Hash
$notices=@(
    'Winflux / MPL 2.0'
    Get-Content -Raw "$root/LICENSE"
    Get-Content -Raw "$PSScriptRoot/ThirdParty.txt"
    'Electron / Chromium, Serein and frontend notices are included in the UI directory.'
    'See UI/LICENSE, UI/LICENSES.chromium.html, UI/THIRD-PARTY.md and UI/SEREIN-*.md.'
    'Astryx Core and Neutral Theme'
    Get-Content -Raw "$PSScriptRoot/Astryx-LICENSE.txt"
)
[IO.File]::WriteAllLines("$desk/Notices.txt",[string[]]$notices)
$reader=[IO.StreamReader]::new($bundle.GetManifestResourceStream('Winflux.Release'))
try{if($reader.ReadToEnd().Trim() -cne $release){throw 'Update check version mismatch'}}finally{$reader.Dispose()}
$files=[ordered]@{}
$rows=foreach($line in Get-Content -LiteralPath "$PSScriptRoot/Payload.txt"){
    if($line -cnotmatch '^(build|[0-9A-F]{64})  ([a-zA-Z0-9_.-]+)$'){throw 'Invalid payload entry'}
    $expected=$Matches[1];$name=$Matches[2]
    if($files.Contains($name) -or $name -in '.','..'){throw 'Duplicate or invalid payload name'}
    $dir=if($name -like 'WinDivert*'){$driver}elseif($name -like 'AppRoute.Desktop*' -or $name -in 'Winflux.exe','Winflux.ico','Notices.txt'){$desk}else{$svc}
    $files[$name]="$dir/$name"
    $hash=(Get-FileHash -LiteralPath $files[$name]).Hash
    if($expected -ceq 'build'){
        if($name -notin 'AppRoute.Service.dll','AppRoute.Contracts.dll','AppRoute.Desktop.dll','AppRoute.Desktop.UI.sha256','Notices.txt','Winflux.ico'){throw "Unpinned input $name"}
    }elseif($hash -cne $expected){throw "Changed input $name"}
    if($name.EndsWith('.exe')){
        $hostName=if($dir -eq $desk){'desktop-host.exe'}else{'service-host.exe'}
        if($hash -ne (Get-FileHash "$build/$hostName").Hash){throw "Stale apphost $name"}
    }
    "$hash  $name"
}
if($files.Count -ne 19){throw 'Unexpected payload count'}
$manifest="$build/SHA256SUMS"
[IO.File]::WriteAllLines($manifest,[string[]]$rows)
$mh=(Get-FileHash $manifest).Hash
$bh=(Get-FileHash "$svc/AppRoute.Service.dll").Hash
$dh=(Get-FileHash "$driver/WinDivert64.sys").Hash
$desktopHash=(Get-FileHash "$desk/AppRoute.Desktop.dll").Hash
$source="namespace Winflux.Setup { internal static class PackagePins { internal const int Count=$($rows.Count); internal const string Version=""$version"",Desktop=""$desktopHash"",Manifest=""$mh"",Broker=""$bh"",Driver=""$dh"",UiArchive=""$archiveHash""; } }"
$layout=[IO.File]::ReadAllText("$PSScriptRoot/SetupWindow.xaml").Replace('"','""')
$source=$source.Replace('internal const int Count',('internal const string Release="'+$release+'", Layout=@"'+$layout+'"; internal const int Count'))
$fileVersion=($release -split '-',2)[0]+'.0'
$source=@"
[assembly: System.Reflection.AssemblyInformationalVersion("$release")]
[assembly: System.Reflection.AssemblyFileVersion("$fileVersion")]
$source
"@
$files['SHA256SUMS']=$manifest
$files['UI.zip']=$archive
$wpf=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\WPF'
$ui=@("/reference:$wpf\WindowsBase.dll","/reference:$wpf\PresentationCore.dll","/reference:$wpf\PresentationFramework.dll",
    '/reference:System.Xaml.dll',"$PSScriptRoot\SetupWindow.cs","$PSScriptRoot\SetupArt.cs","$PSScriptRoot\FolderPicker.cs",
    '/reference:System.IO.Compression.dll',"$PSScriptRoot\UiCompression.cs","$PSScriptRoot\UiPayload.cs","$PSScriptRoot\Layout.cs","$PSScriptRoot\Destination.cs","$root\src\AppRoute.Contracts\InstallLocation.cs")
$csc="$env:SystemRoot/Microsoft.NET/Framework64/v4.0.30319/csc.exe"
function New-SetupImage([string]$Image, [string]$Pins, [string[]]$Names, [switch]$UninstallOnly) {
    # The Framework compiler does not normalize mixed separators for source paths.
    $Image=[IO.Path]::GetFullPath($Image)
    $Pins=[IO.Path]::GetFullPath($Pins)
    $defines='WINFLUX_SETUP;WINFLUX_ASTRYX'
    if($UninstallOnly){$defines+=';WINFLUX_MAINTENANCE'}
    $resources=foreach($key in $Names){"/resource:$([IO.Path]::GetFullPath($files[$key])),Winflux.$key"}
    $sources=@($Pins,"$PSScriptRoot\Program.cs","$PSScriptRoot\Install.cs","$PSScriptRoot\Maintenance.cs",
        "$PSScriptRoot\Upgrade.cs","$root\packaging\setup\SetupHandoffProbe.cs")
    $options=@('/nologo','/platform:x64','/target:winexe','/optimize+','/warnaserror+','/codepage:65001',
        "/define:$defines",'/main:Winflux.Setup.Program',"/win32icon:$desktopRoot\brand\Winflux.ico",
        '/reference:System.ServiceProcess.dll','/reference:System.Windows.Forms.dll','/reference:System.Drawing.dll',
        '/reference:System.Web.Extensions.dll','/reference:Microsoft.CSharp.dll',"/out:$Image")
    & $csc @options @resources @ui @sources
    if($LASTEXITCODE){throw "Setup compile failed: $Image"}
    $process=Start-Process -FilePath $Image -ArgumentList '--self-check' -WindowStyle Hidden -Wait -PassThru
    if($process.ExitCode -ne 0){throw "Internal checks failed $($process.ExitCode) on $Image"}
}

# Compile the inventory-only maintenance image first, so setup pins the exact
# bytes registered for uninstall and for the next version's upgrade check.
$maintenance="$build/Uninstall.exe"
$files['Uninstall.exe']=$maintenance
[IO.File]::WriteAllText("$build/MaintenancePins.cs",$source.Replace('internal const int Count','internal const string Maintenance=""; internal const int Count'))
New-SetupImage $maintenance "$build/MaintenancePins.cs" @('SHA256SUMS','AppRoute.Desktop.UI.sha256') -UninstallOnly
$maintenanceHash=(Get-FileHash -LiteralPath $maintenance).Hash
$maintenanceLength=(Get-Item -LiteralPath $maintenance).Length
if($maintenanceLength -gt 1MB){throw 'Uninstaller contains unexpected payload'}
$exe="$build/WinfluxSetup.exe"
[IO.File]::WriteAllText("$build/Pins.cs",$source.Replace('internal const int Count',('internal const string Maintenance="'+$maintenanceHash+'"; internal const int Count')))
New-SetupImage $exe "$build/Pins.cs" $files.Keys
foreach($file in @($exe,$maintenance,"$desk/Winflux.exe","$desk/AppRoute.Desktop.dll")){
    $info=[Diagnostics.FileVersionInfo]::GetVersionInfo($file)
    if($info.ProductVersion -cne $release -or $info.FileVersion -cne $fileVersion){throw "Unexpected product version on $file"}
}
[pscustomobject]@{
    Path=$exe;Sha256=(Get-FileHash $exe).Hash;Length=(Get-Item $exe).Length;Manifest=$mh;Broker=$bh
    UiArchive=$archiveHash;Maintenance=$maintenanceHash;MaintenanceLength=$maintenanceLength;SelfCheck='Pass'
}|ConvertTo-Json|Set-Content "$build/build.json" -Encoding utf8
Get-Content "$build/build.json"
