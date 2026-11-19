$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms

$notice = Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt'
$app = Join-Path $PSScriptRoot 'MKei.exe'
$driverZip = Join-Path $PSScriptRoot 'VBCABLE_Driver_Pack46.zip'
$version = (Get-Item -LiteralPath $app).VersionInfo.FileVersion
$target = Join-Path $env:LOCALAPPDATA 'Programs\MKei'
$startMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\MKei'

try {
    $installDriver = [System.Windows.Forms.MessageBox]::Show(
        "MKei $version is ready to install.`n`nThe bundled driver is VB-Audio VB-CABLE, a separate donationware product. Its credits and terms are displayed before this installer and will be installed beside MKei.`n`nInstall VB-CABLE now? Choose Yes to open the signed VB-Audio driver installer, No to install MKei without the driver, or Cancel to stop.",
        'MKei Setup — Credits and driver',
        [System.Windows.Forms.MessageBoxButtons]::YesNoCancel,
        [System.Windows.Forms.MessageBoxIcon]::Information)
    if ($installDriver -eq [System.Windows.Forms.DialogResult]::Cancel) { exit 0 }

    if ($installDriver -eq [System.Windows.Forms.DialogResult]::Yes) {
        $driverDir = Join-Path $env:TEMP ('MKei-VBCABLE-' + [guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $driverDir | Out-Null
        Expand-Archive -LiteralPath $driverZip -DestinationPath $driverDir
        $vendorSetup = Join-Path $driverDir 'VBCABLE_Setup_x64.exe'
        if (-not (Test-Path -LiteralPath $vendorSetup)) { throw 'The bundled VB-Audio driver package is incomplete.' }
        $signature = Get-AuthenticodeSignature -LiteralPath $vendorSetup
        if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'BUREL VINCENT') {
            throw 'The bundled VB-Audio installer signature could not be verified.'
        }
        $driverProcess = Start-Process -FilePath $vendorSetup -Verb RunAs -Wait -PassThru
        if ($driverProcess.ExitCode -ne 0) {
            $continue = [System.Windows.Forms.MessageBox]::Show(
                "The VB-Audio installer returned code $($driverProcess.ExitCode). MKei needs VB-CABLE for per-app routing. Continue installing MKei without a confirmed driver install?",
                'MKei Setup — Driver not confirmed',
                [System.Windows.Forms.MessageBoxButtons]::YesNo,
                [System.Windows.Forms.MessageBoxIcon]::Warning)
            if ($continue -ne [System.Windows.Forms.DialogResult]::Yes) { exit 1 }
        }
        Remove-Item -LiteralPath $driverDir -Recurse -Force
    }

    New-Item -ItemType Directory -Path $target -Force | Out-Null
    Copy-Item -LiteralPath $app -Destination (Join-Path $target 'MKei.exe') -Force
    Copy-Item -LiteralPath $notice -Destination (Join-Path $target 'THIRD-PARTY-NOTICES.txt') -Force
    New-Item -ItemType Directory -Path $startMenu -Force | Out-Null
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut((Join-Path $startMenu 'MKei.lnk'))
    $shortcut.TargetPath = Join-Path $target 'MKei.exe'
    $shortcut.WorkingDirectory = $target
    $shortcut.Save()
    [System.Windows.Forms.MessageBox]::Show(
        "MKei $version is installed.`n`nThe third-party credits and terms are in:`n$target\THIRD-PARTY-NOTICES.txt`n`nReboot Windows after installing VB-CABLE.",
        'MKei Setup — Complete',
        [System.Windows.Forms.MessageBoxButtons]::OK,
        [System.Windows.Forms.MessageBoxIcon]::Information) | Out-Null
} catch {
    [System.Windows.Forms.MessageBox]::Show(
        $_.Exception.Message,
        'MKei Setup — Installation failed',
        [System.Windows.Forms.MessageBoxButtons]::OK,
        [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
    exit 1
}
