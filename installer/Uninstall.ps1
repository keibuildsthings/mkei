$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms

function Show-Message($text, $buttons = 'OK', $icon = 'Information') {
    [System.Windows.Forms.MessageBox]::Show($text, 'MKei Uninstall', $buttons, $icon)
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $arguments = '-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}"' -f $PSCommandPath
    $process = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -Verb RunAs -ArgumentList $arguments -Wait -PassThru
    exit $process.ExitCode
}

$target = Split-Path -Parent $PSCommandPath
$startMenu = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\MKei'
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MKei'
$appPath = Join-Path $target 'MKei.exe'
$running = Get-Process -Name MKei -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $appPath }
if ($running) {
    Show-Message "MKei is currently running.`r`n`r`nPlease close MKei, and then run the uninstaller again." 'OK' 'Warning' | Out-Null
    exit 1
}

$confirm = Show-Message "Are you sure you want to completely remove MKei and all of its components?`r`n`r`nYour personal settings, themes and mascot images will be kept." 'YesNo' 'Question'
if ($confirm -ne [System.Windows.Forms.DialogResult]::Yes) { exit 0 }

if (Test-Path -LiteralPath $startMenu) { Remove-Item -LiteralPath $startMenu -Recurse -Force }
if (Test-Path -LiteralPath $uninstallKey) { Remove-Item -LiteralPath $uninstallKey -Recurse -Force }

# This script lives in the folder it removes, so a short-lived helper deletes the folder after this script exits.
$cleanupScript = Join-Path $env:TEMP ('MKei-Uninstall-' + [guid]::NewGuid().ToString('N') + '.ps1')
$escapedTarget = $target.Replace("'", "''")
$escapedCleanup = $cleanupScript.Replace("'", "''")
@"
Start-Sleep -Seconds 2
Remove-Item -LiteralPath '$escapedTarget' -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath '$escapedCleanup' -Force -ErrorAction SilentlyContinue
"@ | Set-Content -LiteralPath $cleanupScript -Encoding UTF8
Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList ('-NoProfile -ExecutionPolicy Bypass -File "{0}"' -f $cleanupScript) -WindowStyle Hidden

Show-Message 'MKei was successfully removed from your computer.' | Out-Null
