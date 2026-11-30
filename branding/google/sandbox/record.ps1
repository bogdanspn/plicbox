# Records the sandbox's screen with ffmpeg. "record.ps1 start" begins, "record.ps1 stop" ends it cleanly.
# The start run keeps ffmpeg's input open and waits for the stop run's flag file, then sends "q" so the file is finished properly.

param([Parameter(Mandatory)][ValidateSet("start", "stop")][string]$Action)

$flag = "$env:TEMP\plicbox-recording.stop"
Add-Type -AssemblyName System.Windows.Forms

if ($Action -eq "stop") {
    if (-not (Get-Process ffmpeg -ErrorAction SilentlyContinue)) {
        [System.Windows.Forms.MessageBox]::Show("Nothing is being recorded.", "Recording") | Out-Null
        return
    }
    New-Item -ItemType File -Force $flag | Out-Null
    return
}

if (Get-Process ffmpeg -ErrorAction SilentlyContinue) {
    [System.Windows.Forms.MessageBox]::Show("Already recording. Use Stop recording first.", "Recording") | Out-Null
    return
}
Remove-Item $flag -ErrorAction SilentlyContinue

$file = "C:\demo\recordings\plicbox-demo-$(Get-Date -Format 'yyyyMMdd-HHmmss').mkv"
$info = New-Object System.Diagnostics.ProcessStartInfo
$info.FileName = "C:\demo\ffmpeg\ffmpeg.exe"
# Whole desktop at 30 fps with the cursor, scaled to fit 1920x1080 whatever the window size, nearly lossless.
$fit = "scale=1920:1080:force_original_aspect_ratio=decrease:flags=lanczos,pad=1920:1080:(ow-iw)/2:(oh-ih)/2"
$info.Arguments = "-hide_banner -loglevel error -f gdigrab -framerate 30 -draw_mouse 1 -i desktop " +
    "-vf $fit -c:v libx264 -preset ultrafast -crf 16 -pix_fmt yuv420p -g 60 `"$file`""
$info.UseShellExecute = $false
$info.RedirectStandardInput = $true
$info.RedirectStandardError = $true
$info.CreateNoWindow = $true
$ffmpeg = [System.Diagnostics.Process]::Start($info)
$errors = $ffmpeg.StandardError.ReadToEndAsync()

while (-not $ffmpeg.HasExited -and -not (Test-Path $flag)) { Start-Sleep -Milliseconds 300 }
if (-not $ffmpeg.HasExited) {
    $ffmpeg.StandardInput.Write("q")
    $ffmpeg.StandardInput.Flush()
    if (-not $ffmpeg.WaitForExit(15000)) { $ffmpeg.Kill() }
}
Remove-Item $flag -ErrorAction SilentlyContinue

if (Test-Path $file) {
    $size = "{0:N0} MB" -f ((Get-Item $file).Length / 1MB)
    [System.Windows.Forms.MessageBox]::Show("Saved $(Split-Path $file -Leaf) ($size).`nIt's in artifacts\google-demo\recordings on the PC.", "Recording") | Out-Null
} else {
    [System.Windows.Forms.MessageBox]::Show("The recording failed:`n$($errors.Result)", "Recording") | Out-Null
}
