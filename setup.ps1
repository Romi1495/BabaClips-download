# Fetches the dependencies: the ObsKit.NET source, the few OBS files BabaClips uses, and WebView2's loader.
# Run once from the project folder:  powershell -ExecutionPolicy Bypass -File setup.ps1
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # Invoke-WebRequest is very slow with the progress bar on

$ObsVersion   = '33.0.3'
$ObsSha256    = '18a68c325adbda6f6082d5281021a8d1e35a6432842800618e8690b71925c107'
$WebView2Version = '1.0.4443.33'
$WebView2Sha256  = 'a570cb0767db31c525040c4f889aa32cedbd71ff92d5fc2e0e98b85f9530d44b'
$ObsKitCommit = 'ac6982483e14b40479d35e080481f7e0e3b9479d'

$root    = $PSScriptRoot
$cache   = Join-Path $root '.cache'
$runtime = Join-Path $root 'runtime'
$obskit  = Join-Path $root 'external/ObsKit.NET'
New-Item -ItemType Directory -Force $cache | Out-Null

function Invoke-Git {
    git @args
    if ($LASTEXITCODE -ne 0) { throw "git $args failed" }
}

if (-not (Test-Path $obskit)) {
    Write-Host 'Getting ObsKit.NET...'
    Invoke-Git clone --quiet https://github.com/Segergren/ObsKit.NET $obskit
}
# The source zip for friends has the right version in it already, without its git history.
if (Test-Path (Join-Path $obskit '.git')) { Invoke-Git -C $obskit checkout --quiet $ObsKitCommit }

$zip = Join-Path $cache "obs-$ObsVersion.zip"
if (-not (Test-Path $zip)) {
    Write-Host "Downloading OBS $ObsVersion (about 235 MB)..."
    $url = "https://github.com/obsproject/obs-studio/releases/download/$ObsVersion/OBS-Studio-$ObsVersion-Windows-x64.zip"
    Invoke-WebRequest $url -OutFile "$zip.part" -UseBasicParsing
    Move-Item "$zip.part" $zip
}
if ((Get-FileHash $zip -Algorithm SHA256).Hash -ne $ObsSha256) {
    Remove-Item $zip
    throw 'The OBS download is corrupt or has changed. Run setup.ps1 again.'
}

# WebView2 itself comes with Windows. This is Microsoft's small DLL that finds it, for the clip window.
$webview = Join-Path $cache "webview2-$WebView2Version.zip"
if (-not (Test-Path $webview)) {
    Write-Host 'Downloading the WebView2 loader (about 9 MB)...'
    Invoke-WebRequest "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$WebView2Version/microsoft.web.webview2.$WebView2Version.nupkg" -OutFile "$webview.part" -UseBasicParsing
    Move-Item "$webview.part" $webview
}
if ((Get-FileHash $webview -Algorithm SHA256).Hash -ne $WebView2Sha256) {
    Remove-Item $webview
    throw 'The WebView2 download is corrupt or has changed. Run setup.ps1 again.'
}

# Only what recording needs. No UI, browser, scripting, streaming or virtual camera, and none of
# OBS's game hook files, so BabaClips can't inject anything into a game.
$bin = 'obs.dll', 'libobs-d3d11.dll', 'libobs-winrt.dll', 'w32-pthreads.dll', 'zlib.dll',
       'avcodec-*.dll', 'avdevice-*.dll', 'avfilter-*.dll', 'avformat-*.dll', 'avutil-*.dll',
       'swresample-*.dll', 'swscale-*.dll', 'libx264-*.dll', 'libcurl.dll', 'librist.dll', 'srt.dll',
       'obs-ffmpeg-mux.exe', 'obs-nvenc-test.exe', 'obs-amf-test.exe', 'obs-qsv-test.exe'
$modules = 'win-capture', 'win-wasapi', 'obs-nvenc', 'obs-ffmpeg', 'obs-outputs', 'obs-x264', 'obs-qsv11'
$skip    = '*.pdb', '*graphics-hook*', '*inject-helper*', '*get-graphics-offsets*', '*obs-vulkan*',
           'compatibility*.json', 'package*.json'

Write-Host 'Extracting...'
if (Test-Path $runtime) { Remove-Item $runtime -Recurse -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try {
    foreach ($entry in $archive.Entries) {
        if ($entry.Name -eq '') { continue }
        if ($skip | Where-Object { $entry.Name -like $_ }) { continue }

        $path = $entry.FullName -replace '\\', '/'
        $target = $null
        if ($path -match '^bin/64bit/[^/]+$') {
            if ($bin | Where-Object { $entry.Name -like $_ }) { $target = $entry.Name }
        }
        elseif ($path -like 'data/libobs/*') { $target = $path }
        elseif ($path -match '^core/([^/]+)/' -and $modules -contains $Matches[1]) {
            if ($path -notlike '*/locale/*' -or $entry.Name -eq 'en-US.ini') { $target = $path }
        }
        if (-not $target) { continue }

        $dest = Join-Path $runtime $target
        New-Item -ItemType Directory -Force (Split-Path $dest) | Out-Null
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dest, $true)
    }
}
finally { $archive.Dispose() }

$archive = [IO.Compression.ZipFile]::OpenRead($webview)
try {
    $loader = $archive.Entries | Where-Object { $_.FullName -eq 'runtimes/win-x64/native/WebView2Loader.dll' }
    if (-not $loader) { throw 'The WebView2 package has an unexpected layout.' }
    [IO.Compression.ZipFileExtensions]::ExtractToFile($loader, (Join-Path $runtime 'WebView2Loader.dll'), $true)
}
finally { $archive.Dispose() }

# OBS is built with Visual C++ and doesn't ship its runtime in the zip.
if ($env:SystemRoot) {
    $missing = 'vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll' |
        Where-Object { -not (Test-Path (Join-Path $env:SystemRoot "System32\$_")) }
    if ($missing) {
        Write-Warning "Missing $($missing -join ', '). Install the Visual C++ x64 runtime: https://aka.ms/vs/17/release/vc_redist.x64.exe"
    }
}

$files = Get-ChildItem $runtime -Recurse -File
if (-not (Test-Path (Join-Path $runtime 'core/win-capture/win-capture.dll'))) { throw 'The OBS zip has an unexpected layout.' }
Write-Host ('Done: {0} files, {1:N0} MB. Next: dotnet run -c Release' -f $files.Count, (($files | Measure-Object Length -Sum).Sum / 1MB))
