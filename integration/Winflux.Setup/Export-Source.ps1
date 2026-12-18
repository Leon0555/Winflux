# Export reviewed source trees from disk, including new files. Never stage the user's worktree.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/../..").Path
if((Get-Location).Path -ne $root){throw 'Run from the project root'}
$a='experiments/Winflux.Astryx'
$paths=@(
    '.gitignore','.gitattributes','Directory.Build.props','global.json','NuGet.Config','LICENSE','AppRoute.slnx',
    'src','tests','integration/Winflux.Setup','integration/Winflux.Attributed','packaging/setup',
    "$a/.gitignore","$a/host","$a/frontend","$a/mocks","$a/brand/Winflux.ico",
    "$a/benchmarks/EditorChecks.cs","$a/benchmarks/PathUpdateChecks.cs","$a/benchmarks/service-control.cjs",
    "$a/benchmarks/service-view.cjs","$a/benchmarks/service-editor.cjs","$a/benchmarks/ui.cjs",
    'docs/coordinator/FnScm20261213/CheckEntry.ps1','docs/coordinator/Setup20261214/CheckProtocolPlan.ps1',
    'scripts/bootstrap-dotnet.ps1'
)
$files=@(git -c core.quotepath=false ls-files --cached --others --exclude-standard -- @paths | Where-Object {
    $_ -notmatch '^tests/.*\.ps1$' -and $_ -notmatch '(^|/)(\.scratch|bin|obj|publish[^/]*|node_modules|\.cache|dist(-installed)?|profiles)/' -and
    $_ -match '(\.(cs|csproj|slnx|props|targets|cpp|vcxproj|h|inf|ts|tsx|cjs|css|mjs|html|svg|ico|xaml|ps1|md|gitignore|gitattributes)|(?:^|/)(Astryx-LICENSE\.txt|ThirdParty\.txt|Version\.txt|Release\.txt|Payload\.txt|pnpm-(lock|workspace)\.yaml|tsconfig\.json|packages\.lock\.json|package\.json|LICENSE|global\.json|NuGet\.Config))$'
} | Sort-Object -Unique)
if($LASTEXITCODE){throw 'Source inventory failed'}
foreach($required in 'integration/Winflux.Setup/ThirdParty.txt','integration/Winflux.Setup/Version.txt','integration/Winflux.Setup/Release.txt','integration/Winflux.Setup/Payload.txt',"$a/frontend/src/main.tsx","$a/frontend/pnpm-lock.yaml","$a/host/packages.lock.json",'src/AppRoute.Service/packages.lock.json'){
    if($required -notin $files){throw "Missing $required"}
}
$out=New-Item -ItemType Directory -Path $Destination
$hashes=[ordered]@{}
$zip=[IO.Compression.ZipFile]::Open("$out/source.zip",[IO.Compression.ZipArchiveMode]::Create)
try{
    foreach($file in $files){
        $item=Get-Item -LiteralPath $file
        if($item.LinkType -or !$item.FullName.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase)){throw $file}
        $hashes[$file]=(Get-FileHash -LiteralPath $item.FullName).Hash
        [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip,$item.FullName,$file)
    }
}finally{$zip.Dispose()}
$verify=[IO.Compression.ZipFile]::OpenRead("$out/source.zip")
try{
    if($verify.Entries.Count -ne $hashes.Count){throw 'Incomplete archive'}
    foreach($item in $verify.Entries){
        $stream=$item.Open()
        try{if((Get-FileHash -InputStream $stream).Hash -cne $hashes[$item.FullName]){throw $item.FullName}}finally{$stream.Dispose()}
    }
}finally{$verify.Dispose()}
$hashes.GetEnumerator()|ForEach-Object {"$($_.Value)  $($_.Key)"}|Set-Content -LiteralPath "$out/source.sha256"
"Verified $($files.Count) files. Archive SHA-256 $((Get-FileHash -LiteralPath "$out/source.zip").Hash)"
