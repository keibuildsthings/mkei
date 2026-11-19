$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    try {
        $arguments = '-NoProfile -ExecutionPolicy Bypass -File "{0}"' -f $PSCommandPath
        $process = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -Verb RunAs -ArgumentList $arguments -Wait -PassThru
        exit $process.ExitCode
    } catch {
        [System.Windows.Forms.MessageBox]::Show(
            'MKei Setup needs administrator permission to install under Program Files and register the app for all users.',
            'MKei Setup - Permission required',
            [System.Windows.Forms.MessageBoxButtons]::OK,
            [System.Windows.Forms.MessageBoxIcon]::Warning) | Out-Null
        exit 1
    }
}

$notice = Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt'
$app = Join-Path $PSScriptRoot 'MKei.exe'
$uninstaller = Join-Path $PSScriptRoot 'Uninstall.ps1'
$driverZip = Join-Path $PSScriptRoot 'VBCABLE_Driver_Pack46.zip'
$version = (Get-Item -LiteralPath $app).VersionInfo.FileVersion -replace '\.0$', ''
$target = Join-Path $env:ProgramFiles 'MKei'
$legacyTarget = Join-Path $env:LOCALAPPDATA 'Programs\MKei'
$commonStartMenu = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\MKei'
$legacyStartMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\MKei'
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MKei'

try {
    $oldAppProcess = Get-Process -Name MKei -ErrorAction SilentlyContinue | Where-Object { $_.Path -in @((Join-Path $target 'MKei.exe'), (Join-Path $legacyTarget 'MKei.exe')) }
    if ($oldAppProcess) {
        # MKei's own "Update now" closes MKei right after starting setup, so give it a moment to exit.
        $oldAppProcess | Wait-Process -Timeout 20 -ErrorAction SilentlyContinue
        if ($oldAppProcess | Where-Object { -not $_.HasExited }) { throw 'Close MKei before installing this update, then run setup again.' }
    }

    $installDriver = [System.Windows.Forms.MessageBox]::Show(
        "MKei $version is ready to install for all users under Program Files.`n`nThe bundled driver is VB-Audio VB-CABLE, a separate donationware product. Its credits and terms are displayed before this installer and will be installed beside MKei.`n`nInstall VB-CABLE now? Choose Yes to open the signed VB-Audio driver installer, No to install MKei without the driver, or Cancel to stop.",
        'MKei Setup - Credits and driver',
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
        $driverProcess = Start-Process -FilePath $vendorSetup -Wait -PassThru
        if ($driverProcess.ExitCode -ne 0) {
            $continue = [System.Windows.Forms.MessageBox]::Show(
                "The VB-Audio installer returned code $($driverProcess.ExitCode). MKei needs VB-CABLE for per-app routing. Continue installing MKei without a confirmed driver install?",
                'MKei Setup - Driver not confirmed',
                [System.Windows.Forms.MessageBoxButtons]::YesNo,
                [System.Windows.Forms.MessageBoxIcon]::Warning)
            if ($continue -ne [System.Windows.Forms.DialogResult]::Yes) { exit 1 }
        }
        Remove-Item -LiteralPath $driverDir -Recurse -Force
    }

    New-Item -ItemType Directory -Path $target -Force | Out-Null
    Copy-Item -LiteralPath $app -Destination (Join-Path $target 'MKei.exe') -Force
    Copy-Item -LiteralPath $notice -Destination (Join-Path $target 'THIRD-PARTY-NOTICES.txt') -Force
    Copy-Item -LiteralPath $uninstaller -Destination (Join-Path $target 'Uninstall.ps1') -Force

    New-Item -ItemType Directory -Path $commonStartMenu -Force | Out-Null
    $shell = New-Object -ComObject WScript.Shell
    $shortcut = $shell.CreateShortcut((Join-Path $commonStartMenu 'MKei.lnk'))
    $shortcut.TargetPath = Join-Path $target 'MKei.exe'
    $shortcut.WorkingDirectory = $target
    $shortcut.IconLocation = "$target\MKei.exe,0"
    $shortcut.Save()

    New-Item -Path $uninstallKey -Force | Out-Null
    $uninstallCommand = '"{0}" -NoProfile -ExecutionPolicy Bypass -File "{1}"' -f (Join-Path $PSHOME 'powershell.exe'), (Join-Path $target 'Uninstall.ps1')
    $estimatedSize = [int][Math]::Ceiling((Get-Item -LiteralPath (Join-Path $target 'MKei.exe')).Length / 1KB)
    $properties = @{
        DisplayName = "MKei $version"
        DisplayVersion = $version
        Publisher = 'MKei'
        InstallLocation = $target
        DisplayIcon = (Join-Path $target 'MKei.exe')
        UninstallString = $uninstallCommand
        URLInfoAbout = 'https://github.com/heyimnotkei/mkei'
        NoModify = 1
        NoRepair = 1
        EstimatedSize = $estimatedSize
    }
    foreach ($property in $properties.GetEnumerator()) {
        $type = if ($property.Value -is [int]) { 'DWord' } else { 'String' }
        New-ItemProperty -Path $uninstallKey -Name $property.Key -Value $property.Value -PropertyType $type -Force | Out-Null
    }

    if ((Test-Path -LiteralPath $legacyTarget) -and ($legacyTarget -ne $target)) {
        $legacyProcess = Get-Process -Name MKei -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq (Join-Path $legacyTarget 'MKei.exe') }
        if ($legacyProcess) { throw 'Close the previous per-user MKei copy before running this setup again.' }
        Remove-Item -LiteralPath $legacyTarget -Recurse -Force
    }
    if (Test-Path -LiteralPath $legacyStartMenu) { Remove-Item -LiteralPath $legacyStartMenu -Recurse -Force }

    [System.Windows.Forms.MessageBox]::Show(
        "MKei $version is installed for all users.`n`nFind it in Start or Windows search. Revo Uninstaller and Windows Installed Apps will list it as MKei.`n`nThe third-party credits and terms are in:`n$target\THIRD-PARTY-NOTICES.txt`n`nYour user settings are preserved when MKei is uninstalled. Reboot after installing VB-CABLE.",
        'MKei Setup - Complete',
        [System.Windows.Forms.MessageBoxButtons]::OK,
        [System.Windows.Forms.MessageBoxIcon]::Information) | Out-Null
} catch {
    [System.Windows.Forms.MessageBox]::Show(
        $_.Exception.Message,
        'MKei Setup - Installation failed',
        [System.Windows.Forms.MessageBoxButtons]::OK,
        [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
    exit 1
}
