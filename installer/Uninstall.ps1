$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $arguments = '-NoProfile -ExecutionPolicy Bypass -File "{0}"' -f $PSCommandPath
    $process = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -Verb RunAs -ArgumentList $arguments -Wait -PassThru
    exit $process.ExitCode
}

$target = Split-Path -Parent $PSCommandPath
$startMenu = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\MKei'
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MKei'
$appPath = Join-Path $target 'MKei.exe'
$running = Get-Process -Name MKei -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $appPath }
if ($running) {
    [System.Windows.Forms.MessageBox]::Show(
        'Close MKei before uninstalling it, then try again.',
        'MKei Uninstall',
        [System.Windows.Forms.MessageBoxButtons]::OK,
        [System.Windows.Forms.MessageBoxIcon]::Warning) | Out-Null
    exit 1
}

$confirm = [System.Windows.Forms.MessageBox]::Show(
    'Remove MKei from this computer? Your settings, themes, and mascot uploads will be kept.',
    'MKei Uninstall',
    [System.Windows.Forms.MessageBoxButtons]::YesNo,
    [System.Windows.Forms.MessageBoxIcon]::Question)
if ($confirm -ne [System.Windows.Forms.DialogResult]::Yes) { exit 0 }

if (Test-Path -LiteralPath $startMenu) { Remove-Item -LiteralPath $startMenu -Recurse -Force }
if (Test-Path -LiteralPath $uninstallKey) { Remove-Item -LiteralPath $uninstallKey -Recurse -Force }

$cleanupScript = Join-Path $env:TEMP ('MKei-Uninstall-' + [guid]::NewGuid().ToString('N') + '.ps1')
$escapedTarget = $target.Replace("'", "''")
$escapedCleanup = $cleanupScript.Replace("'", "''")
@"
Start-Sleep -Seconds 2
Remove-Item -LiteralPath '$escapedTarget' -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -LiteralPath '$escapedCleanup' -Force -ErrorAction SilentlyContinue
"@ | Set-Content -LiteralPath $cleanupScript -Encoding UTF8
Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -ArgumentList ('-NoProfile -ExecutionPolicy Bypass -File "{0}"' -f $cleanupScript) -WindowStyle Hidden
