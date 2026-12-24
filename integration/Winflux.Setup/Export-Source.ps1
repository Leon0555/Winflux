# Export reviewed source trees from disk, including new files. Never stage the user's worktree.
[CmdletBinding()]
param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
$root=(Resolve-Path "$PSScriptRoot/../..").Path
if((Get-Location).Path -ne $root){throw 'Run from the project root'}
$a='src/Winflux.Desktop'
$vendor = foreach ($component in 'electron','layouts','motion','tokens','ui') {
    "$a/frontend/vendor/serein-$component-1.0.1-c7d225b.tgz"
}
$lock = Get-Content -LiteralPath "$a/frontend/pnpm-lock.yaml" -Raw
$paths=@(
    '.gitignore','.gitattributes','.editorconfig','Directory.Build.props','global.json','NuGet.Config','LICENSE','AppRoute.slnx',
    'README.md','CHANGELOG.md','docs/development.md','docs/screenshots.md','docs/guide.md','docs/images','docs/architecture',
    'src','legacy/AppRoute.Desktop','tests','integration/Winflux.Setup','integration/Winflux.Attributed',
    'packaging/alpha','packaging/daily','packaging/setup','scripts/bootstrap-dotnet.ps1'
)
$files=@(git -c core.quotepath=false ls-files --cached --others --exclude-standard -- @paths | Where-Object {
    $_ -notmatch '(^|/)(\.scratch|\.tmp|bin|obj|publish[^/]*|node_modules|\.cache|dist(-installed)?|profiles)/' -and
    ($_ -cin $vendor -or $_ -match '(\.(cs|csproj|slnx|props|targets|cpp|vcxproj|h|inf|ts|tsx|cjs|css|mjs|html|svg|ico|xaml|ps1|md|png|gitignore|gitattributes|editorconfig)|(?:^|/)(Astryx-LICENSE\.txt|ThirdParty\.txt|Version\.txt|Release\.txt|Payload\.txt|pnpm-(lock|workspace)\.yaml|tsconfig\.json|packages\.lock\.json|package\.json|LICENSE|global\.json|NuGet\.Config))$') -and
    (Test-Path -LiteralPath $_ -PathType Leaf)
} | Sort-Object -Unique)
if($LASTEXITCODE){throw 'Source inventory failed'}
$requiredInputs = @(
    'integration/Winflux.Setup/ThirdParty.txt'
    'integration/Winflux.Setup/Version.txt'
    'integration/Winflux.Setup/Release.txt'
    'integration/Winflux.Setup/Payload.txt'
    'integration/Winflux.Attributed/WinDivertAddress.cs'
    "$a/frontend/src/main.tsx"
    "$a/frontend/src/Host.ts"
    "$a/frontend/electron/main.cjs"
    "$a/frontend/tools/package-windows.mjs"
    "$a/frontend/tools/version.mjs"
    "$a/frontend/tools/vendor-serein.mjs"
    "$a/frontend/vendor/SEREIN-LICENSE.md"
    "$a/frontend/vendor/SEREIN-TRADEMARKS.md"
    "$a/frontend/vendor/SEREIN-THIRD-PARTY.md"
    "$a/frontend/pnpm-lock.yaml"
    "$a/host/packages.lock.json"
    "$a/host/Winflux.Desktop.csproj"
    'tests/Check-Routing.ps1'
    'tests/Winflux.Network/CheckEntry.ps1'
    'tests/Winflux.Network/CheckProtocolPlan.ps1'
    'src/AppRoute.Service/packages.lock.json'
)
foreach ($required in $requiredInputs + $vendor) {
    if($required -notin $files){throw "Missing $required"}
}
$out=New-Item -ItemType Directory -Path $Destination
$hashes=[ordered]@{}
$zip=[IO.Compression.ZipFile]::Open("$out/source.zip",[IO.Compression.ZipArchiveMode]::Create)
try{
    foreach($file in $files){
        $item=Get-Item -LiteralPath $file
        if($item.LinkType -or !$item.FullName.StartsWith($root+'\',[StringComparison]::OrdinalIgnoreCase)){throw $file}
        if ($file -cin $vendor) {
            $sha = [Convert]::ToBase64String([Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes($item.FullName)))
            if (!$lock.Contains("integrity: sha512-$sha, tarball: file:vendor/$($item.Name)}")) { throw "Unpinned vendor input $file" }
        }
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
