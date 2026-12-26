# Version is like 1.2 or 1.2.1, never 1.2.0, because the app compares it with its own.
# Makes the download for friends: a zip with BabaClips ready to run, and one with its source, which the
# licence of OBS asks for. Run it through release.cmd. It only writes to the release folder.
param([Parameter(Mandatory)][ValidatePattern('^(?!0\.0$)(0|[1-9]\d*)\.(0|[1-9]\d*)(\.[1-9]\d*)?$')][string]$Version)
$ErrorActionPreference = 'Stop'

$root  = $PSScriptRoot
$work  = Join-Path $root 'obj/release'
$out   = Join-Path $root 'release'
$name  = "BabaClips-$Version"

# A list of what may go out, not of what may not, so a stray note or key in this folder is never published.
# CLAUDE.md is left out on purpose.
$sourceFiles   = 'LICENSE', 'README.md', '.gitignore', 'BabaClips.csproj', 'app.manifest', 'setup.ps1',
                 'install.cmd', 'install.ps1', 'release.cmd', 'release.ps1', 'site.cmd'
$sourceFolders = 'src', 'icons', 'sounds', 'cloud', 'friends', 'external/ObsKit.NET'
$neverPublish  = '*.csv', '*.dat', '*.pem', '*.pfx', '.env*'

function Copy-Source([string]$to) {
    foreach ($file in $sourceFiles) { Copy-Item (Join-Path $root $file) $to }
    foreach ($folder in $sourceFolders) {
        $from = (Get-Item (Join-Path $root $folder)).FullName
        foreach ($file in Get-ChildItem $from -Recurse -File) {   # without -Force, so .git stays behind
            $relative = $file.FullName.Substring($from.Length + 1)
            if ($relative -match '(^|[\\/])(bin|obj|\.git|__pycache__)[\\/]') { continue }
            if ($neverPublish | Where-Object { $file.Name -like $_ }) { throw "$($file.FullName) doesn't belong in a download. Move it out of this folder first." }
            $dest = Join-Path (Join-Path $to $folder) $relative
            New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
            Copy-Item $file.FullName $dest
        }
    }
    $keys = Get-ChildItem $to -Recurse -File -Force | Select-String -Pattern '\b(AKIA|ASIA)[A-Z0-9]{16}\b' -CaseSensitive -List
    if ($keys) { throw "There's an AWS key in $($keys[0].Path). Nothing was made." }
}

try {
    foreach ($need in 'runtime/obs.dll', 'runtime/WebView2Loader.dll', 'external/ObsKit.NET/src') {
        if (-not (Test-Path (Join-Path $root $need))) {
            throw "$need is missing. Run this first: powershell -ExecutionPolicy Bypass -File setup.ps1"
        }
    }
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
    $app    = Join-Path $work "app/$name"
    $source = Join-Path $work "source/$name-source"
    New-Item -ItemType Directory -Force $app, $source, $out | Out-Null

    Copy-Source $source

    Write-Host 'Building...'
    # Self-contained: .NET comes along, so friends don't have to install it.
    $build = Join-Path $work 'build'
    dotnet publish (Join-Path $root 'BabaClips.csproj') -c Release -r win-x64 --self-contained --artifacts-path $build "-p:Version=$Version" --nologo -v quiet
    if ($LASTEXITCODE -ne 0) { throw 'The build failed, so nothing was made.' }
    $published = Join-Path $build 'publish/BabaClips/release_win-x64'
    foreach ($file in 'BabaClips.exe', 'coreclr.dll', 'obs.dll', 'WebView2Loader.dll', 'core/win-capture/win-capture.dll', 'data/libobs/default.effect') {
        if (-not (Test-Path (Join-Path $published $file))) { throw "The build has no $file, so nothing was made." }
    }

    Move-Item $published (Join-Path $app 'app')
    Copy-Item (Join-Path $root 'friends/*') $app
    Copy-Item (Join-Path $root 'install.ps1') $app
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $app 'LICENSE.txt')

    Write-Host 'Zipping...'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    foreach ($folder in $app, $source) {
        $zip = Join-Path $out "$(Split-Path $folder -Leaf).zip"
        $skip = (Get-Item $folder).Parent.FullName.Length + 1
        if (Test-Path $zip) { Remove-Item $zip }
        # One file at a time, because CreateFromDirectory in Windows PowerShell writes "\" in the names. Zips use "/",
        # and unzip on GitHub's Linux machine counts anything else as an error.
        $archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
        try {
            foreach ($file in Get-ChildItem $folder -Recurse -File -Force) {
                $name = $file.FullName.Substring($skip).Replace('\', '/')
                [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $file.FullName, $name, 'Optimal')
            }
        }
        finally { $archive.Dispose() }
        Write-Host ('  {0}, {1:N0} MB' -f $zip, ((Get-Item $zip).Length / 1MB))
    }
    Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue
    Write-Host 'Done. Nothing is online. To publish, use the Publish a version action on GitHub.'
    exit 0
}
catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}
