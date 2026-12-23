# Cleanly stops QuickVoice and removes its Task Scheduler and legacy Run entries.
# Pass -RemoveFolder to also delete this project directory.
param(
    [switch]$RemoveFolder
)

$ErrorActionPreference = 'SilentlyContinue'

Write-Output "Stopping QuickVoice..."
Get-Process -Name 'QuickVoice' | Stop-Process -Force

Write-Output "Removing scheduled task 'QuickVoice'..."
Unregister-ScheduledTask -TaskName 'QuickVoice' -Confirm:$false

Write-Output "Removing legacy HKCU Run entry (if present)..."
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'QuickVoice'

Write-Output "Done. Auto-start entries removed."

if ($RemoveFolder) {
    $root = Split-Path -Parent $MyInvocation.MyCommand.Path
    Write-Output "Removing folder: $root"
    Start-Process -FilePath 'cmd.exe' -ArgumentList "/c timeout /t 1 /nobreak >nul & rmdir /s /q `"$root`"" -WindowStyle Hidden
} else {
    Write-Output "You can now delete this folder manually."
}
