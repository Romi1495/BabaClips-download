# Builds BabaClips and installs it for this Windows account, outside the build folder. Run it through
# install.cmd. Running it again updates the installed copy. Nothing here needs administrator rights,
# except -Administrator and -NoAdministrator, for which Windows asks.
# In the zip that release.ps1 makes for friends, the built program sits beside this file in app, and is used as it is.
param([switch]$Startup, [switch]$NoStartup, [switch]$Administrator, [switch]$NoAdministrator)
$ErrorActionPreference = 'Stop'

$root   = $PSScriptRoot
$build  = Join-Path $root 'obj\install'
$target = Join-Path $env:LOCALAPPDATA 'Programs\BabaClips'   # not %LOCALAPPDATA%\BabaClips, which holds the settings
$ready  = Join-Path $root 'app'
$isReady = Test-Path (Join-Path $ready 'BabaClips.exe')
$exe    = Join-Path $target 'BabaClips.exe'
$needed = 'BabaClips.exe', 'obs.dll', 'core\win-capture\win-capture.dll', 'data\libobs\default.effect'
$startMenuLink = Join-Path ([Environment]::GetFolderPath('Programs')) 'BabaClips.lnk'
$startupLink   = Join-Path ([Environment]::GetFolderPath('Startup')) 'BabaClips.lnk'

function Get-Running { @(Get-CimInstance Win32_Process -Filter "Name = 'BabaClips.exe'") }

# If BabaClips runs as administrator, Windows doesn't show its command lines. But it keeps this log open while it captures.
function Test-LogInUse {
    $log = Join-Path $env:LOCALAPPDATA 'BabaClips\engine.log'
    if (-not (Test-Path $log)) { return $false }
    try { [IO.File]::Open($log, 'Open', 'Write', 'ReadWrite').Dispose(); return $false }
    catch { return $true }
}

function Assert-NotCapturing {
    $running = Get-Running
    if (($running | Where-Object { $_.CommandLine -match '\sengine\s' }) -or ($running -and (Test-LogInUse))) {
        throw 'BabaClips is capturing right now. Close the game, or choose "Stop capturing" in the tray menu, then try again.'
    }
}

# Asks the tray to quit the way Windows does when it shuts down or an installer needs a program closed,
# so it closes the clip window too, and a trim finishes first.
function Stop-BabaClips {
    if (-not (Get-Running)) { return }
    Write-Host 'Closing BabaClips...'
    Add-Type -Namespace Win32 -Name User -MemberDefinition @'
[DllImport("user32", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindowW(string cls, string title);
[DllImport("user32")] public static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
'@
    $tray = [Win32.User]::FindWindowW('BabaClipsTray', 'BabaClips')
    if ($tray -ne [IntPtr]::Zero) {
        [void][Win32.User]::PostMessageW($tray, 0x16, [IntPtr]1, [IntPtr]1)   # WM_ENDSESSION, ENDSESSION_CLOSEAPP
    }
    $deadline = (Get-Date).AddSeconds(40)
    while (Get-Running) {
        if ((Get-Date) -gt $deadline) {
            throw 'BabaClips is still running. Quit it from the tray, close any .\site preview, then try again.'
        }
        Start-Sleep -Milliseconds 300
    }
}

function New-Link([string]$path) {
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($path)
    $link.TargetPath = $exe
    $link.WorkingDirectory = $target
    $link.Description = 'Game recorder and clip sharer'
    $link.Save()
}

try {
    if ($Startup -and $NoStartup) { throw 'Choose either -Startup or -NoStartup.' }
    if ($Administrator -and $NoAdministrator) { throw 'Choose either -Administrator or -NoAdministrator.' }
    if ($isReady) {
        # OBS needs these and doesn't bring them. Most gaming PCs have them.
        $missing = 'vcruntime140.dll', 'vcruntime140_1.dll', 'msvcp140.dll' |
            Where-Object { -not (Test-Path (Join-Path $env:SystemRoot "System32\$_")) }
        if ($missing) {
            throw 'BabaClips needs the Visual C++ runtime from Microsoft. Install https://aka.ms/vs/17/release/vc_redist.x64.exe and open Install again.'
        }
    }
    elseif (-not (Test-Path (Join-Path $root 'runtime\obs.dll'))) {
        throw 'The OBS files are missing. Run this first: powershell -ExecutionPolicy Bypass -File setup.ps1'
    }
    Assert-NotCapturing

    if ($isReady) { $published = $ready }
    else {
        # A separate output folder, so a copy running from bin doesn't block the build, and a build that
        # fails leaves the installed copy alone.
        Write-Host 'Building...'
        if (Test-Path $build) { Remove-Item $build -Recurse -Force }
        dotnet publish (Join-Path $root 'BabaClips.csproj') -c Release --artifacts-path $build --nologo -v quiet
        if ($LASTEXITCODE -ne 0) { throw 'The build failed, so nothing was installed.' }
        $published = Join-Path $build 'publish\BabaClips\release'
    }
    foreach ($file in $needed) {
        if (Test-Path (Join-Path $published $file)) { continue }
        if ($isReady) { throw "This folder has no app\$file, so nothing was installed. Delete the folder, extract the whole zip again with Extract All, and open Install in the new one." }
        throw "The build has no $file, so nothing was installed."
    }

    if ($isReady -and -not $Startup -and -not $NoStartup -and -not (Test-Path $exe)) {
        $Startup = (Read-Host 'Start BabaClips with Windows from now on? (y/n)') -match '^\s*y'
        if (-not $Administrator -and -not $NoAdministrator) {
            Write-Host ''
            Write-Host 'If a game runs as administrator, the BabaClips keys only work there if BabaClips does too.'
            Write-Host 'It then has full control of this PC, so say no if you are not sure. You can change it later in Settings.'
            $Administrator = (Read-Host 'Run BabaClips as administrator? (y/n)') -match '^\s*y'
        }
    }

    Assert-NotCapturing   # a game may have started during the build
    Stop-BabaClips

    # /MIR also removes files that a newer version no longer has.
    robocopy $published $target /MIR /R:5 /W:1 /NJH /NJS /NDL /NFL /NP | Out-Null
    if ($LASTEXITCODE -ge 8) { throw "Copying to $target failed (robocopy code $LASTEXITCODE). Run this again." }
    foreach ($file in $needed) {
        if (-not (Test-Path (Join-Path $target $file))) { throw "$file is missing in $target after copying. Something on this PC may have removed it, such as a virus scanner. Run this again." }
    }

    New-Link $startMenuLink
    if ($Startup) { New-Link $startupLink }
    if ($NoStartup -and (Test-Path $startupLink)) { Remove-Item $startupLink }

    if ($Administrator -or $NoAdministrator) {
        $onOff = if ($Administrator) { 'on' } else { 'off' }
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        Write-Host 'Windows asks for your permission now...'
        $code = 1
        try { $code = (Start-Process $exe -ArgumentList 'administrator', $onOff, $me -Verb RunAs -Wait -PassThru).ExitCode } catch { }
        if ($code -eq 0) { Write-Host "Running as administrator is $onOff." }
        else { Write-Host 'That did not work, so whether BabaClips runs as administrator stays as it was. You can try again in Settings.' -ForegroundColor Yellow }
    }

    Start-Process $exe -WorkingDirectory $target
    if (-not $isReady) { Remove-Item $build -Recurse -Force -ErrorAction SilentlyContinue }

    Write-Host "BabaClips is installed and running. Its icon is in the tray, and it's in the Start menu."
    if (Test-Path $startupLink) { Write-Host 'It starts with Windows.' }
    elseif ($isReady) { Write-Host 'It does not start with Windows.' }
    else { Write-Host 'It does not start with Windows. To change that: .\install -Startup' }
    exit 0
}
catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    exit 1
}
