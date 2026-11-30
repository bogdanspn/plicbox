# Runs inside the sandbox when it signs in (start-sandbox.ps1 sets this up).
# Quiets Edge, installs Plicbox from the release build and puts the recording shortcuts on the desktop.

$ErrorActionPreference = "Continue"
Start-Transcript -Path "C:\demo\logs\setup-$(Get-Date -Format 'yyyyMMdd-HHmmss').log" | Out-Null # artifacts\google-demo\logs on the PC

# Edge: no first-run pages, no password or form saving, no sidebar or shopping pop-ups that would show up on camera.
$edge = "HKLM:\SOFTWARE\Policies\Microsoft\Edge"
New-Item -Force $edge | Out-Null
@{
    HideFirstRunExperience = 1; PasswordManagerEnabled = 0; AutofillAddressEnabled = 0; AutofillCreditCardEnabled = 0
    DefaultBrowserSettingEnabled = 0; BrowserSignin = 0; SyncDisabled = 1; HubsSidebarEnabled = 0
    EdgeShoppingAssistantEnabled = 0; ShowRecommendationsEnabled = 0; PromotionalTabsEnabled = 0
    NewTabPageContentEnabled = 0; NewTabPageQuickLinksEnabled = 0; PersonalizationReportingEnabled = 0
}.GetEnumerator() | ForEach-Object { New-ItemProperty -Force -Path $edge -Name $_.Key -Value $_.Value -PropertyType DWord | Out-Null }
New-ItemProperty -Force -Path $edge -Name ApplicationLocaleValue -Value "en-US" -PropertyType String | Out-Null

# WebView2 is in the sandbox but its loader can't find it on its own there (WebView2Feedback issue 5697). Plicbox 0.1.26
# and later then name its folder themselves; older builds show no message bodies in the sandbox.

# Install Plicbox. The installer starts the app when it's done; close it so it can be started on camera.
Copy-Item "C:\demo\installer\Plicbox.App-win-Setup.exe" "$env:TEMP\Plicbox-Setup.exe"
(Start-Process "$env:TEMP\Plicbox-Setup.exe" -ArgumentList "--silent" -PassThru).WaitForExit()
for ($i = 0; $i -lt 30; $i++) {
    $app = Get-Process Plicbox.App -ErrorAction SilentlyContinue
    if ($app) { Start-Sleep -Seconds 2; $app | Stop-Process -Force; break }
    Start-Sleep -Seconds 1
}

# Desktop shortcuts for recording.
$desktop = [Environment]::GetFolderPath("Desktop")
$shell = New-Object -ComObject WScript.Shell
foreach ($action in "Start", "Stop") {
    $link = $shell.CreateShortcut((Join-Path $desktop "$action recording.lnk"))
    $link.TargetPath = "powershell.exe"
    $link.Arguments = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File C:\demo\scripts\record.ps1 $($action.ToLower())"
    $link.WindowStyle = 7 # minimised, so the console barely flashes
    $link.IconLocation = if ($action -eq "Start") { "imageres.dll,18" } else { "imageres.dll,93" }
    $link.Save()
}

$installed = Get-ChildItem $env:LOCALAPPDATA -Filter Plicbox.App.exe -Recurse -Depth 3 -ErrorAction SilentlyContinue | Select-Object -First 1
$webviewOk = Test-Path "${env:ProgramFiles(x86)}\Microsoft\EdgeWebView\Application\*\msedgewebview2.exe"
"Plicbox: $($installed.FullName)"; "WebView2: $webviewOk"
Stop-Transcript | Out-Null

Add-Type -AssemblyName System.Windows.Forms
$message = if ($installed -and $webviewOk) { "Ready. Plicbox is in the Start menu; use Start recording on the desktop when you are." }
           else { "Setup didn't finish (Plicbox: $([bool]$installed), WebView2: $webviewOk). The log is in artifacts\google-demo\logs on the PC." }
[System.Windows.Forms.MessageBox]::Show($message, "Plicbox demo") | Out-Null
