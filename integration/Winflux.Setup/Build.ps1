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
$sdk=Join-Path $desktopRoot '.cache/nuget/microsoft.web.webview2/1.0.4402.50'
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
$assets=Get-ChildItem -File -Recurse $web | Where-Object Name -ne 'frontend-licenses.md'
if($assets.Count -lt 3 -or $assets.Name -notcontains 'index.html' -or $assets.Name -notcontains 'tide.svg'){throw 'Missing web assets'}
$resources=@($bundle.GetManifestResourceNames() | Where-Object { $_.StartsWith('Winflux.Web/') })
if($resources.Count -ne $assets.Count){throw 'Web asset count mismatch'}
# The preview uses reserved example addresses and fixed timestamps. None belong in the installed bundle.
foreach ($script in $assets | Where-Object Extension -eq '.js') {
    $content = [IO.File]::ReadAllText($script.FullName)
    if ($content -match '192\.0\.2\.10|proxy\.example|14:35:09|14:34:27') {
        throw "Preview data in installed asset: $($script.Name)"
    }
}
foreach($asset in $assets){
    $name='Winflux.Web/'+[IO.Path]::GetRelativePath($web,$asset.FullName).Replace('\','/')
    $resource=$resources | Where-Object { $_.Replace('\','/') -ceq $name }
    if(!$resource -or $asset.Extension -notin '.html','.svg','.js','.css','.woff2'){throw "Unexpected web resource $name"}
    $stream=$bundle.GetManifestResourceStream($resource)
    try{if((Get-FileHash -InputStream $stream).Hash -ne (Get-FileHash $asset.FullName).Hash){throw "Stale desktop resource $name"}}
    finally{$stream.Dispose()}
}
Write-Output "Verified $($assets.Count) embedded pages and assets"
if((Get-FileHash "$desk/WebView2Loader.dll").Hash -ne (Get-FileHash "$sdk/runtimes/win-x64/native/WebView2Loader.dll").Hash){throw 'Loader mismatch'}
$notices=@(
    'Winflux / MPL 2.0'
    Get-Content -Raw "$root/LICENSE"
    Get-Content -Raw "$PSScriptRoot/ThirdParty.txt"
    'Microsoft WebView2 SDK'
    Get-Content -Raw "$sdk/LICENSE.txt"
    Get-Content -Raw "$sdk/NOTICE.txt"
    'Astryx Core and Neutral Theme'
    Get-Content -Raw "$PSScriptRoot/Astryx-LICENSE.txt"
    'Figtree'
    Get-Content -Raw "$front/node_modules/@astryxdesign/theme-neutral/fonts/figtree.LICENSE.txt"
    Get-Content -Raw "$web/frontend-licenses.md"
)
[IO.File]::WriteAllLines("$desk/Notices.txt",[string[]]$notices)
$labels=foreach($resource in $resources | Where-Object { $_.EndsWith('.js') }){
    $reader=[IO.StreamReader]::new($bundle.GetManifestResourceStream($resource))
    try{[regex]::Matches($reader.ReadToEnd(),'构建号 [0-9.]+|Winflux [0-9]+\.[0-9]+\.[0-9]+(?:-rc\.[0-9]+)?') | ForEach-Object Value}finally{$reader.Dispose()}
}
if(@($labels).Count -ne 2 -or $labels -cnotcontains "构建号 $version" -or $labels -cnotcontains "Winflux $release"){throw "Embedded release labels mismatch: $labels"}
$reader=[IO.StreamReader]::new($bundle.GetManifestResourceStream('Winflux.Release'))
try{if($reader.ReadToEnd().Trim() -cne $release){throw 'Update check version mismatch'}}finally{$reader.Dispose()}
$files=[ordered]@{}
$rows=foreach($line in Get-Content -LiteralPath "$PSScriptRoot/Payload.txt"){
    if($line -cnotmatch '^(build|[0-9A-F]{64})  ([a-zA-Z0-9_.-]+)$'){throw 'Invalid payload entry'}
    $expected=$Matches[1];$name=$Matches[2]
    if($files.Contains($name) -or $name -in '.','..'){throw 'Duplicate or invalid payload name'}
    $dir=if($name -like 'WinDivert*'){$driver}elseif($name -like 'AppRoute.Desktop*' -or $name -like '*WebView2*' -or $name -in 'Winflux.ico','Notices.txt'){$desk}else{$svc}
    $files[$name]="$dir/$name"
    $hash=(Get-FileHash -LiteralPath $files[$name]).Hash
    if($expected -ceq 'build'){
        if($name -notin 'AppRoute.Service.dll','AppRoute.Contracts.dll','AppRoute.Desktop.dll','Notices.txt','Winflux.ico'){throw "Unpinned input $name"}
    }elseif($hash -cne $expected){throw "Changed input $name"}
    if($name.EndsWith('.exe')){
        $hostName=if($dir -eq $desk){'desktop-host.exe'}else{'service-host.exe'}
        if($hash -ne (Get-FileHash "$build/$hostName").Hash){throw "Stale apphost $name"}
    }
    "$hash  $name"
}
if($files.Count -ne 22){throw 'Unexpected payload count'}
$manifest="$build/SHA256SUMS"
[IO.File]::WriteAllLines($manifest,[string[]]$rows)
$mh=(Get-FileHash $manifest).Hash
$bh=(Get-FileHash "$svc/AppRoute.Service.dll").Hash
$dh=(Get-FileHash "$driver/WinDivert64.sys").Hash
$desktopHash=(Get-FileHash "$desk/AppRoute.Desktop.dll").Hash
$source="namespace Winflux.Setup { internal static class PackagePins { internal const int Count=$($rows.Count); internal const string Version=""$version"",Desktop=""$desktopHash"",Manifest=""$mh"",Broker=""$bh"",Driver=""$dh""; } }"
$layout=[IO.File]::ReadAllText("$PSScriptRoot/SetupWindow.xaml").Replace('"','""')
$source=$source.Replace('internal const int Count',('internal const string Release="'+$release+'", Layout=@"'+$layout+'"; internal const int Count'))
[IO.File]::WriteAllText("$build/Pins.cs",$source)
$files['SHA256SUMS']=$manifest
$resources=foreach($key in $files.Keys){"/resource:$([IO.Path]::GetFullPath($files[$key])),Winflux.$key"}
$exe="$build\WinfluxSetup.exe"
$wpf=Join-Path $env:SystemRoot 'Microsoft.NET\Framework64\v4.0.30319\WPF'
$ui=@("/reference:$wpf\WindowsBase.dll","/reference:$wpf\PresentationCore.dll","/reference:$wpf\PresentationFramework.dll",
    '/reference:System.Xaml.dll',"$PSScriptRoot\SetupWindow.cs","$PSScriptRoot\SetupArt.cs","$PSScriptRoot\FolderPicker.cs",
    "$PSScriptRoot\Layout.cs","$PSScriptRoot\Destination.cs","$root\src\AppRoute.Contracts\InstallLocation.cs")
& "$env:SystemRoot/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /platform:x64 /target:winexe /optimize+ /warnaserror+ /codepage:65001 "/define:WINFLUX_SETUP;WINFLUX_ASTRYX" /main:Winflux.Setup.Program "/win32icon:$desktopRoot\brand\Winflux.ico" /reference:System.ServiceProcess.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll /reference:Microsoft.CSharp.dll "/out:$exe" @resources @ui "$build\Pins.cs" "$PSScriptRoot\Program.cs" "$PSScriptRoot\Install.cs" "$PSScriptRoot\Maintenance.cs" "$PSScriptRoot\Upgrade.cs" packaging\setup\SetupHandoffProbe.cs
if($LASTEXITCODE){throw 'Setup compile failed'}
$process=Start-Process -FilePath $exe -ArgumentList '--self-check' -WindowStyle Hidden -Wait -PassThru
if($process.ExitCode -ne 0){throw "Setup internal checks failed $($process.ExitCode)"}
[pscustomobject]@{Path=$exe;Sha256=(Get-FileHash $exe).Hash;Length=(Get-Item $exe).Length;Manifest=$mh;Broker=$bh;SelfCheck='Pass'}|ConvertTo-Json|Set-Content "$build/build.json" -Encoding utf8
Get-Content "$build/build.json"
