# Opens a clean Windows Sandbox for recording Google's verification video (see ../demo-video.md).
# Nothing from this PC's browsers, passwords or passkeys is in there, and it's wiped when the window closes.
# The sandbox installs the release build from artifacts\releases and puts "Start recording" and "Stop recording" on its desktop.
# Recordings land in artifacts\google-demo\recordings on this PC, so they survive the sandbox closing.
# Needs Windows Sandbox (Containers-DisposableClientVM) and ffmpeg (winget install Gyan.FFmpeg).

$ErrorActionPreference = "Stop"
$repo = Split-Path (Split-Path (Split-Path $PSScriptRoot))
$setup = Join-Path $repo "artifacts\releases\Plicbox.App-win-Setup.exe"
if (-not (Test-Path $setup)) { throw "No release build at $setup. Run release.ps1 first." }

$ffmpeg = (Get-Command ffmpeg -ErrorAction SilentlyContinue).Source
if (-not $ffmpeg) {
    $ffmpeg = (Get-ChildItem -Recurse -Filter ffmpeg.exe "$env:LOCALAPPDATA\Microsoft\WinGet\Packages" -ErrorAction SilentlyContinue | Select-Object -First 1).FullName
}
if (-not $ffmpeg) { throw "ffmpeg not found. Install it with: winget install Gyan.FFmpeg" }

$work = Join-Path $repo "artifacts\google-demo"
$recordings = Join-Path $work "recordings"
$logs = Join-Path $work "logs"
New-Item -ItemType Directory -Force $recordings, $logs | Out-Null

$wsb = Join-Path $work "plicbox-demo.wsb"
@"
<Configuration>
  <Networking>Enable</Networking>
  <vGPU>Enable</vGPU><!-- off gives a black screen -->
  <ClipboardRedirection>Enable</ClipboardRedirection>
  <AudioInput>Disable</AudioInput>
  <VideoInput>Disable</VideoInput>
  <PrinterRedirection>Disable</PrinterRedirection>
  <MappedFolders>
    <MappedFolder><HostFolder>$(Split-Path $setup)</HostFolder><SandboxFolder>C:\demo\installer</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$(Split-Path $ffmpeg)</HostFolder><SandboxFolder>C:\demo\ffmpeg</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$PSScriptRoot</HostFolder><SandboxFolder>C:\demo\scripts</SandboxFolder><ReadOnly>true</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$recordings</HostFolder><SandboxFolder>C:\demo\recordings</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
    <MappedFolder><HostFolder>$logs</HostFolder><SandboxFolder>C:\demo\logs</SandboxFolder><ReadOnly>false</ReadOnly></MappedFolder>
  </MappedFolders>
  <LogonCommand>
    <Command>powershell.exe -NoProfile -ExecutionPolicy Bypass -File C:\demo\scripts\setup.ps1</Command>
  </LogonCommand>
</Configuration>
"@ | Set-Content -Encoding UTF8 $wsb

# Only one sandbox can run. Shut down any earlier one properly: closing its window by force leaves it running unseen,
# and the new one then fails with "too many sessions established to that server".
if (Get-Command wsb -ErrorAction SilentlyContinue) {
    wsb list | ForEach-Object { if ($_.Trim()) { Write-Host "Shutting down the earlier sandbox"; wsb stop --id $_.Trim() } }
    for ($i = 0; $i -lt 60 -and (Get-Process vmmemWindowsSandbox -ErrorAction SilentlyContinue); $i++) { Start-Sleep -Seconds 1 }
}

Start-Process $wsb
Write-Host "Starting the sandbox. Recordings go to $recordings"

# Maximise the sandbox window. It takes the PC's display scaling (150% here), so a smaller window leaves too little room;
# the recording is at full screen resolution and gets scaled to 1080p when it's edited.
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class SandboxWindow {
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr hWnd, IntPtr after, int x, int y, int w, int h, uint flags);
}
"@
[SandboxWindow]::SetProcessDPIAware() | Out-Null

$window = [IntPtr]::Zero
for ($i = 0; $i -lt 90 -and $window -eq [IntPtr]::Zero; $i++) {
    Start-Sleep -Seconds 1
    $p = Get-Process | Where-Object { $_.MainWindowTitle -like "Windows Sandbox*" -and $_.MainWindowHandle -ne 0 } | Select-Object -First 1
    if ($p) { $window = $p.MainWindowHandle }
}
if ($window -eq [IntPtr]::Zero) {
    Write-Warning "Couldn't find the sandbox window. Maximise it by hand before recording."
    return
}

Start-Sleep -Seconds 3 # let it finish opening first
[SandboxWindow]::ShowWindow($window, 3) | Out-Null # SW_MAXIMIZE
Write-Host "Sandbox maximised. Wait for its 'Ready' message, and don't resize it while recording."
