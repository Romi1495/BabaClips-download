# Version is like 1.2 or 1.2.1, never 1.2.0, because the app compares it with its own.
# Makes the downloads for friends. Run it through release.cmd. It only writes to the release folder.
#   BabaClips-Setup.exe     the installer. Its name has no version, so a link to the newest one never changes
#   BabaClips-1.2.zip       the same program, for the Update button. src/Updates.cs counts on its name and on the app folder in it
#   BabaClips-1.2-source.zip  the source, which the licence of OBS asks for
param([Parameter(Mandatory)][ValidatePattern('^(?!0\.0$)(0|[1-9]\d*)\.(0|[1-9]\d*)(\.[1-9]\d*)?$')][string]$Version)
$ErrorActionPreference = 'Stop'

$root  = $PSScriptRoot
$work  = Join-Path $root 'obj/release'
$out   = Join-Path $root 'release'
$name  = "BabaClips-$Version"

# Inno Setup makes the installer. This is its compiler as a package. Its programs are signed by Inno Setup's maker (Pyrsys B.V.).
$InnoVersion = '7.1.1'
$InnoSha256  = '116cc1548c861f2f9bb9aef9b3017ed834e49804b6435853a8b6ba2e8f76ba67'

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

function Get-Inno {
    $folder = Join-Path $root ".cache/inno-$InnoVersion"
    $iscc = Join-Path $folder 'tools/ISCC.exe'
    if (Test-Path $iscc) { return $iscc }
    Write-Host 'Downloading Inno Setup (about 8 MB)...'
    $ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is very slow with the progress bar on
    $package = "$folder.zip"
    New-Item -ItemType Directory -Force (Split-Path $folder) | Out-Null
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/tools.innosetup/$InnoVersion/tools.innosetup.$InnoVersion.nupkg" -OutFile $package -UseBasicParsing
    if ((Get-FileHash $package -Algorithm SHA256).Hash -ne $InnoSha256) {
        Remove-Item $package
        throw 'The Inno Setup download is corrupt or has changed. Try again.'
    }
    if (Test-Path "$folder.part") { Remove-Item "$folder.part" -Recurse -Force }
    [IO.Compression.ZipFile]::ExtractToDirectory($package, "$folder.part")
    Move-Item "$folder.part" $folder
    Remove-Item $package
    return $iscc
}

try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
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

    # In the program's folder, so an update brings them too.
    Copy-Item (Join-Path $root 'friends/READ ME.txt') $published
    Copy-Item (Join-Path $root 'LICENSE') (Join-Path $published 'LICENSE.txt')
    Add-Content (Join-Path $published 'files.txt') 'READ ME.txt', 'LICENSE.txt'

    Write-Host 'Making the installer...'
    $setup = Join-Path $out 'BabaClips-Setup.exe'
    if (Test-Path $setup) { Remove-Item $setup }
    & (Get-Inno) /Q "/DVersion=$Version" "/DApp=$published" "/O$out" (Join-Path $root 'friends/Setup.iss')
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $setup)) { throw 'The installer could not be made.' }
    Write-Host ('  {0}, {1:N0} MB' -f $setup, ((Get-Item $setup).Length / 1MB))

    Move-Item $published (Join-Path $app 'app')
    Set-Content (Join-Path $app 'READ ME FIRST.txt') 'BabaClips uses this zip to update itself. To install it, get BabaClips-Setup.exe instead: https://github.com/Romi1495/BabaClips-download/releases/latest'

    Write-Host 'Zipping...'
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
