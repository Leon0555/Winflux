# Keep the archive deterministic. Its index is also installed next to the
# desktop app so that later installers can authenticate the exact old tree.
function Write-UiArchive([string]$Source, [string[]]$Names, [string]$Archive) {
    if (-not ('Winflux.Setup.UiCompression' -as [type])) {
        Add-Type -Path "$PSScriptRoot/UiCompression.cs"
    }
    $codec = [Winflux.Setup.UiCompression]::new()
    $zip = [IO.Compression.ZipFile]::Open($Archive, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $Names) {
            $entry = $zip.CreateEntry($name, [IO.Compression.CompressionLevel]::NoCompression)
            $entry.ExternalAttributes = 0
            $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $dest = $entry.Open()
            try {
                $inputFile = [IO.File]::OpenRead([IO.Path]::Combine($Source,$name))
                try { $codec.Pack($inputFile, $dest) } finally { $inputFile.Dispose() }
            } finally { $dest.Dispose() }
        }
    } finally { $zip.Dispose() }
}

function New-UiPackage([string]$Source, [string]$Archive, [string]$Index, [string]$Release, [string]$Version) {
    $files = [Collections.Generic.SortedDictionary[string,string]]::new([StringComparer]::Ordinal)
    $labels = [Collections.Generic.List[string]]::new()
    $pending = [Collections.Generic.Stack[IO.DirectoryInfo]]::new()
    $pending.Push([IO.DirectoryInfo]::new($Source))
    while ($pending.Count) {
        $dir = $pending.Pop()
        if ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected linked directory $dir" }
        foreach ($item in $dir.EnumerateFileSystemInfos()) {
            $name = [IO.Path]::GetRelativePath($Source,$item.FullName).Replace('\','/')
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link $name" }
            if ($item -is [IO.DirectoryInfo]) {
                if ($name -cnotin 'locales','resources','resources/app','resources/app/dist','resources/app/dist/assets',
                    'resources/app/dist/marks','resources/app/electron') { throw "Unexpected UI directory $name" }
                $pending.Push($item)
                continue
            }
            if (!$item.Length -or $name.Length -gt 90 -or $name -cnotmatch '^[A-Za-z0-9_./-]+$') {
                throw "Unexpected UI file $name"
            }
            if ($item.Extension -in '.js','.cjs') {
                $text = [IO.File]::ReadAllText($item.FullName)
                if ($text -match '192\.0\.2\.10|proxy\.example|14:35:09|14:34:27') {
                    throw "Preview data in installed asset $name"
                }
                foreach ($match in [regex]::Matches($text,'构建号 [0-9.]+|Winflux [0-9]+\.[0-9]+\.[0-9]+(?:-rc\.[0-9]+)?')) {
                    $labels.Add($match.Value)
                }
            }
            $files.Add($name,(Get-FileHash -LiteralPath $item.FullName).Hash)
        }
    }
    # Pin the Electron 45.8.2 win32-x64 files, including licenses and both shipped locales.
    # The frontend verifies the original exe before branding it.
    $runtime = foreach ($pair in $files.GetEnumerator()) {
        if (!$pair.Key.StartsWith('resources/',[StringComparison]::Ordinal) -and
            $pair.Key -cnotin 'Winflux.UI.exe','THIRD-PARTY.md','SEREIN-LICENSE.md','SEREIN-TRADEMARKS.md','SEREIN-THIRD-PARTY.md') {
            "$($pair.Value)  $($pair.Key)"
        }
    }
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes(($runtime -join "`n"))))
    if ($digest -cne '52ABA5D8FF0571112659A3B7C4023F1D58BB4C9C2BF207D10BD50C7410C8A10D') {
        throw "Unexpected Electron runtime $digest"
    }
    $metadata = Get-Content -LiteralPath "$Source/resources/app/package.json" -Raw | ConvertFrom-Json
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo("$Source/Winflux.UI.exe")
    if ($labels.Count -ne 2 -or $labels -cnotcontains "构建号 $Version" -or $labels -cnotcontains "Winflux $Release") {
        throw "Installed UI release labels mismatch: $labels"
    }
    if ($metadata.version -cne $Release -or $metadata.build -cne $Version -or $metadata.main -cne 'electron/main.cjs' -or
        $info.ProductVersion -cne $Release -or $info.ProductName -cne 'Winflux') { throw 'Installed UI metadata mismatch' }
    $rows = foreach ($pair in $files.GetEnumerator()) { "$($pair.Value)  $($pair.Key)" }
    [IO.File]::WriteAllLines($Index, [string[]]$rows, [Text.UTF8Encoding]::new($false))
    Write-UiArchive $Source $files.Keys $Archive
    Write-Host "Packaged $($files.Count) Electron files"
}
