# MKei Setup Wizard: installs, or updates an existing installation, for all users under Program Files.
# -Preview shows the wizard without administrator rights and without changing anything (for checking the pages).
param([switch]$Preview)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
[System.Windows.Forms.Application]::EnableVisualStyles()

function Show-Message($text, $buttons = 'OK', $icon = 'Information') {
    [System.Windows.Forms.MessageBox]::Show($text, 'MKei Setup', $buttons, $icon)
}

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $Preview -and -not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    try {
        $arguments = '-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "{0}"' -f $PSCommandPath
        $process = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') -Verb RunAs -ArgumentList $arguments -Wait -PassThru
        exit $process.ExitCode
    } catch {
        Show-Message 'Setup requires administrative privileges to install MKei for all users. Setup will now exit.' 'OK' 'Warning' | Out-Null
        exit 1
    }
}

$notice = Join-Path $PSScriptRoot 'THIRD-PARTY-NOTICES.txt'
$app = Join-Path $PSScriptRoot 'MKei.exe'
$uninstaller = Join-Path $PSScriptRoot 'Uninstall.ps1'
$driverZip = Join-Path $PSScriptRoot 'VBCABLE_Driver_Pack46.zip'
$version = (Get-Item -LiteralPath $app).VersionInfo.FileVersion -replace '\.0$', ''
$target = Join-Path $env:ProgramFiles 'MKei'
$installedExe = Join-Path $target 'MKei.exe'
$legacyTarget = Join-Path $env:LOCALAPPDATA 'Programs\MKei'
$commonStartMenu = Join-Path $env:ProgramData 'Microsoft\Windows\Start Menu\Programs\MKei'
$legacyStartMenu = Join-Path $env:APPDATA 'Microsoft\Windows\Start Menu\Programs\MKei'
$uninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\MKei'

$installedVersion = $null
foreach ($existing in @($installedExe, (Join-Path $legacyTarget 'MKei.exe'))) {
    if (-not $installedVersion -and (Test-Path -LiteralPath $existing)) {
        $installedVersion = (Get-Item -LiteralPath $existing).VersionInfo.FileVersion -replace '\.0$', ''
    }
}
$isUpdate = [bool]$installedVersion
$driverPresent = [bool](Get-PnpDevice -FriendlyName '*VB-Audio Virtual Cable*' -ErrorAction SilentlyContinue)
$script:exitCode = 0
$script:installed = $false
$script:driverInstalled = $false

# ---------------- Window ----------------

$form = New-Object System.Windows.Forms.Form
$form.Text = "MKei $version Setup"
$form.ClientSize = New-Object System.Drawing.Size(500, 360)
$form.FormBorderStyle = 'FixedDialog'
$form.MaximizeBox = $false
$form.MinimizeBox = $false
$form.StartPosition = 'CenterScreen'
$form.Font = New-Object System.Drawing.Font('Segoe UI', 9)
try { $form.Icon = [System.Drawing.Icon]::ExtractAssociatedIcon($app) } catch { }

function New-Label($text, $x, $y, $w, $h) {
    $label = New-Object System.Windows.Forms.Label
    $label.Text = $text
    $label.Location = New-Object System.Drawing.Point($x, $y)
    $label.Size = New-Object System.Drawing.Size($w, $h)
    return $label
}

$header = New-Object System.Windows.Forms.Panel
$header.BackColor = [System.Drawing.Color]::White
$header.SetBounds(0, 0, 500, 58)
$title = New-Label '' 16 10 470 20
$title.Font = New-Object System.Drawing.Font('Segoe UI', 9, [System.Drawing.FontStyle]::Bold)
$subtitle = New-Label '' 30 32 455 20
$header.Controls.AddRange(@($title, $subtitle))
$topLine = New-Label '' 0 58 500 2
$topLine.BorderStyle = 'Fixed3D'
$bottomLine = New-Label '' 0 312 500 2
$bottomLine.BorderStyle = 'Fixed3D'

function New-Button($text, $x) {
    $button = New-Object System.Windows.Forms.Button
    $button.Text = $text
    $button.SetBounds($x, 325, 75, 24)
    $form.Controls.Add($button)
    return $button
}
$back = New-Button '< Back' 236
$next = New-Button 'Next >' 312
$cancel = New-Button 'Cancel' 405
$form.Controls.AddRange(@($header, $topLine, $bottomLine))
$form.AcceptButton = $next

function New-Page {
    $panel = New-Object System.Windows.Forms.Panel
    $panel.SetBounds(0, 60, 500, 252)
    $panel.Visible = $false
    $form.Controls.Add($panel)
    return $panel
}

# ---------------- Pages ----------------

$welcome = New-Page
$welcomeText = if ($isUpdate) {
    $(if ($installedVersion -eq $version) { "This wizard will reinstall MKei $version." }
      else { "This wizard will update MKei from version $installedVersion to version $version." }) + "`r`n`r`n" +
    "Your settings, themes and mascot images will be preserved. If MKei is running, it will be closed during the update."
} else {
    "This wizard will install MKei $version on your computer.`r`n`r`n" +
    "MKei processes the audio of each application separately: channel layout, volume, equalizer and pitch, " +
    "as well as microphone noise suppression and effects."
}
$welcome.Controls.Add((New-Label ($welcomeText + "`r`n`r`nIt is recommended that you close all other applications before continuing.`r`n`r`nClick Next to continue, or Cancel to exit Setup.") 30 20 440 220))

$license = New-Page
$license.Controls.Add((New-Label 'Please read the following license information, including the credits and terms of the artwork and third-party components included with MKei.' 30 10 440 34))
$notices = New-Object System.Windows.Forms.TextBox
$notices.Multiline = $true
$notices.ReadOnly = $true
$notices.ScrollBars = 'Both'
$notices.WordWrap = $false # the notices file is already broken into short lines
$notices.BackColor = [System.Drawing.Color]::White
$notices.Font = New-Object System.Drawing.Font('Consolas', 8)
$notices.SetBounds(30, 46, 440, 150)
$notices.Text = (Get-Content -LiteralPath $notice -Raw) -replace "(?<!`r)`n", "`r`n"
$accept = New-Object System.Windows.Forms.RadioButton
$accept.Text = 'I &accept the terms'
$accept.SetBounds(30, 202, 300, 20)
$decline = New-Object System.Windows.Forms.RadioButton
$decline.Text = 'I &do not accept the terms'
$decline.SetBounds(30, 224, 300, 20)
$decline.Checked = $true
$license.Controls.AddRange(@($notices, $accept, $decline))

$components = New-Page
$components.Controls.Add((New-Label 'Destination folder:' 30 14 440 18))
$folder = New-Object System.Windows.Forms.TextBox
$folder.Text = $target
$folder.ReadOnly = $true
$folder.SetBounds(30, 34, 440, 22)
$appBox = New-Object System.Windows.Forms.CheckBox
$appBox.Text = 'MKei application (required)'
$appBox.Checked = $true
$appBox.Enabled = $false
$appBox.SetBounds(30, 74, 440, 20)
$driverBox = New-Object System.Windows.Forms.CheckBox
$driverBox.Text = 'VB-Audio Virtual Cable driver'
$driverBox.Checked = -not $driverPresent
$driverBox.SetBounds(30, 98, 440, 20)
$driverNote = if ($driverPresent) { 'The driver is already installed on this computer and does not need to be installed again.' }
              else { 'Required for per-application audio processing. The driver is a separate product by VB-Audio Software, distributed as donationware. A restart is required after it is installed.' }
$components.Controls.AddRange(@($folder, $appBox, $driverBox, (New-Label $driverNote 48 120 422 50)))

$ready = New-Page
$readyText = New-Label '' 30 20 440 220
$ready.Controls.Add($readyText)

$progressPage = New-Page
$status = New-Label 'Preparing...' 30 30 440 20
$progress = New-Object System.Windows.Forms.ProgressBar
$progress.SetBounds(30, 56, 440, 20)
$progressPage.Controls.AddRange(@($status, $progress))

$finish = New-Page
$finishText = New-Label '' 30 20 440 110
$launch = New-Object System.Windows.Forms.CheckBox
$launch.Text = '&Launch MKei'
$launch.Checked = $true
$launch.SetBounds(30, 140, 440, 20)
$restart = New-Object System.Windows.Forms.CheckBox
$restart.Text = '&Restart the computer now'
$restart.SetBounds(30, 164, 440, 20)
$finish.Controls.AddRange(@($finishText, $launch, $restart))

$pages = @($welcome, $license, $components, $ready, $progressPage, $finish)
$headings = @(
    @("Welcome to the MKei Setup Wizard", $(if (-not $isUpdate) { "Install MKei $version" } elseif ($installedVersion -eq $version) { "Reinstall MKei $version" } else { "Update MKei to version $version" })),
    @('License Agreement', 'Please review the license terms before continuing.'),
    @('Select Components', 'Choose the location and the components to install.'),
    @('Ready to Install', $(if ($isUpdate) { 'Setup is ready to update MKei on your computer.' } else { 'Setup is ready to install MKei on your computer.' })),
    @($(if ($isUpdate) { 'Updating' } else { 'Installing' }), 'Please wait while Setup applies the changes.'),
    @('Completing the MKei Setup Wizard', '')
)
$script:page = 0

function Show-Page($index) {
    $script:page = $index
    for ($i = 0; $i -lt $pages.Count; $i++) { $pages[$i].Visible = ($i -eq $index) }
    $title.Text = $headings[$index][0]
    $subtitle.Text = $headings[$index][1]
    $back.Enabled = $index -ge 1 -and $index -le 3
    $back.Visible = $index -le 3
    $next.Enabled = $index -ne 4 -and ($index -ne 1 -or $accept.Checked)
    $next.Text = switch ($index) { 3 { if ($isUpdate) { '&Update' } else { '&Install' } } 5 { '&Finish' } default { '&Next >' } }
    $cancel.Enabled = $index -le 3
    if ($index -eq 3) {
        $lines = @("Destination folder:`r`n    $target", '', 'Components:', "    MKei $version")
        if ($driverBox.Checked) { $lines += '    VB-Audio Virtual Cable driver' }
        $verb = if ($isUpdate) { 'Update' } else { 'Install' }
        $readyText.Text = ($lines -join "`r`n") + "`r`n`r`nClick $verb to continue, or Back to review or change any settings."
    }
}

$accept.Add_CheckedChanged({ if ($script:page -eq 1) { $next.Enabled = $accept.Checked } })

# ---------------- Installation ----------------

function Set-Status($text, $percent) {
    $status.Text = $text
    $progress.Value = $percent
    [System.Windows.Forms.Application]::DoEvents()
}

function Wait-Process-Responsive($process) {
    while (-not $process.HasExited) {
        [System.Windows.Forms.Application]::DoEvents()
        Start-Sleep -Milliseconds 100
    }
}

function Invoke-Install {
    Set-Status 'Closing MKei...' 5
    while ($true) {
        $running = @(Get-Process -Name MKei -ErrorAction SilentlyContinue | Where-Object { $_.Path -in @($installedExe, (Join-Path $legacyTarget 'MKei.exe')) })
        # MKei closes itself after starting an update; allow it up to 20 seconds to hand back its audio routes.
        for ($i = 0; $i -lt 200 -and ($running | Where-Object { -not $_.HasExited }); $i++) {
            [System.Windows.Forms.Application]::DoEvents()
            Start-Sleep -Milliseconds 100
        }
        if (-not ($running | Where-Object { -not $_.HasExited })) { break }
        $answer = Show-Message "MKei is currently running.`r`n`r`nPlease close MKei, then click Retry to continue, or Cancel to exit Setup." 'RetryCancel' 'Warning'
        if ($answer -ne 'Retry') { throw 'Setup was cancelled.' }
    }

    if ($driverBox.Checked) {
        Set-Status 'Installing the VB-Audio Virtual Cable driver. Follow the instructions in the driver installer...' 20
        if (-not $Preview) {
            $driverDir = Join-Path $env:TEMP ('MKei-VBCABLE-' + [guid]::NewGuid().ToString('N'))
            New-Item -ItemType Directory -Path $driverDir | Out-Null
            Expand-Archive -LiteralPath $driverZip -DestinationPath $driverDir
            $vendorSetup = Join-Path $driverDir 'VBCABLE_Setup_x64.exe'
            if (-not (Test-Path -LiteralPath $vendorSetup)) { throw 'The driver package included with Setup is incomplete.' }
            $signature = Get-AuthenticodeSignature -LiteralPath $vendorSetup
            if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'BUREL VINCENT') {
                throw 'The digital signature of the driver installer could not be verified.'
            }
            $driverProcess = Start-Process -FilePath $vendorSetup -PassThru
            Wait-Process-Responsive $driverProcess
            Remove-Item -LiteralPath $driverDir -Recurse -Force -ErrorAction SilentlyContinue
            if ($driverProcess.ExitCode -ne 0) {
                $answer = Show-Message "The driver installer reported an error (code $($driverProcess.ExitCode)). MKei requires this driver for per-application audio processing.`r`n`r`nDo you want to continue installing MKei without it?" 'YesNo' 'Warning'
                if ($answer -ne 'Yes') { throw 'Setup was cancelled.' }
            } else {
                $script:driverInstalled = $true
            }
        } else { $script:driverInstalled = $true }
    }

    Set-Status 'Copying files...' 60
    if (-not $Preview) {
        New-Item -ItemType Directory -Path $target -Force | Out-Null
        Copy-Item -LiteralPath $app -Destination $installedExe -Force
        Copy-Item -LiteralPath $notice -Destination (Join-Path $target 'THIRD-PARTY-NOTICES.txt') -Force
        Copy-Item -LiteralPath $uninstaller -Destination (Join-Path $target 'Uninstall.ps1') -Force
    }

    Set-Status 'Creating shortcuts...' 75
    if (-not $Preview) {
        New-Item -ItemType Directory -Path $commonStartMenu -Force | Out-Null
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut((Join-Path $commonStartMenu 'MKei.lnk'))
        $shortcut.TargetPath = $installedExe
        $shortcut.WorkingDirectory = $target
        $shortcut.IconLocation = "$installedExe,0"
        $shortcut.Save()
    }

    Set-Status 'Registering the application...' 85
    if (-not $Preview) {
        New-Item -Path $uninstallKey -Force | Out-Null
        $uninstallCommand = '"{0}" -NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "{1}"' -f (Join-Path $PSHOME 'powershell.exe'), (Join-Path $target 'Uninstall.ps1')
        $properties = @{
            DisplayName = "MKei $version"
            DisplayVersion = $version
            Publisher = 'MKei'
            InstallLocation = $target
            DisplayIcon = $installedExe
            UninstallString = $uninstallCommand
            URLInfoAbout = 'https://github.com/keibuildsthings/mkei'
            NoModify = 1
            NoRepair = 1
            EstimatedSize = [int][Math]::Ceiling((Get-Item -LiteralPath $installedExe).Length / 1KB)
        }
        foreach ($property in $properties.GetEnumerator()) {
            $type = if ($property.Value -is [int]) { 'DWord' } else { 'String' }
            New-ItemProperty -Path $uninstallKey -Name $property.Key -Value $property.Value -PropertyType $type -Force | Out-Null
        }
    }

    Set-Status 'Removing files from the previous installation...' 95
    if (-not $Preview) {
        if ((Test-Path -LiteralPath $legacyTarget) -and ($legacyTarget -ne $target)) { Remove-Item -LiteralPath $legacyTarget -Recurse -Force }
        if (Test-Path -LiteralPath $legacyStartMenu) { Remove-Item -LiteralPath $legacyStartMenu -Recurse -Force }
    }
    Set-Status 'Done.' 100
}

function Complete-Install {
    try {
        Invoke-Install
        $script:installed = $true
        $done = if ($isUpdate) { "MKei has been updated to version $version." } else { "MKei $version has been installed on your computer." }
        $finishText.Text = "$done`r`n`r`nThe application can be started from the Start menu. A copy of the license information is located in the installation folder.`r`n`r`nClick Finish to exit Setup."
        if ($script:driverInstalled) { $finishText.Text = $finishText.Text -replace 'Click Finish', "A restart is required to complete the driver installation.`r`n`r`nClick Finish" }
        $restart.Visible = $script:driverInstalled
        $restart.Checked = $false # never restart without the user asking: they may have unsaved work open
        $launch.Visible = -not $script:driverInstalled
    } catch {
        $script:exitCode = 1
        if ($_.Exception.Message -ne 'Setup was cancelled.') {
            Show-Message "Setup could not complete the installation.`r`n`r`n$($_.Exception.Message)" 'OK' 'Error' | Out-Null
        }
        $finishText.Text = 'Setup was not completed. MKei was not ' + $(if ($isUpdate) { 'updated' } else { 'installed' }) + '.' + "`r`n`r`nClick Finish to exit Setup."
        $launch.Visible = $false
        $restart.Visible = $false
    }
    Show-Page 5
}

# Setup runs with administrator rights (Windows also auto-elevates any "...Setup.exe"), and MKei must not:
# handing the path to explorer.exe from an elevated process silently did nothing. A one-off scheduled task
# runs it as the signed-in user with normal rights. Priority 4 = normal (tasks default to below normal,
# which would starve MKei's audio threads). Deleting the task afterwards doesn't stop the program.
# ponytail: assumes the elevating admin is the signed-in user (true for the usual UAC prompt); a different
# admin account entered at the prompt would get MKei on their account instead.
function Start-AsSignedInUser($path) {
    $name = 'MKei-Launch-' + [guid]::NewGuid().ToString('N')
    try {
        $action = New-ScheduledTaskAction -Execute $path -WorkingDirectory (Split-Path -Parent $path)
        $principal = New-ScheduledTaskPrincipal -UserId "$env:USERDOMAIN\$env:USERNAME" -LogonType Interactive -RunLevel Limited
        $settings = New-ScheduledTaskSettingsSet -Priority 4 -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit 0
        Register-ScheduledTask -TaskName $name -Action $action -Principal $principal -Settings $settings -Force | Out-Null
        Start-ScheduledTask -TaskName $name
        Start-Sleep -Seconds 2
    } catch {
        Show-Message "MKei could not be started automatically. Please start it from the Start menu.`r`n`r`n$($_.Exception.Message)" 'OK' 'Warning' | Out-Null
    } finally {
        Unregister-ScheduledTask -TaskName $name -Confirm:$false -ErrorAction SilentlyContinue
    }
}

# ---------------- Navigation ----------------

$next.Add_Click({
    switch ($script:page) {
        3 { Show-Page 4; Complete-Install }
        5 {
            $script:finished = $true
            if ($script:installed -and -not $Preview) {
                if ($restart.Visible -and $restart.Checked) { Restart-Computer -Force }
                elseif ($launch.Visible -and $launch.Checked) { Start-AsSignedInUser $installedExe }
            }
            $form.Close()
        }
        default { Show-Page ($script:page + 1) }
    }
})
$back.Add_Click({ Show-Page ($script:page - 1) })
$cancel.Add_Click({ $form.Close() })
$form.Add_FormClosing({
    param($sender, $e)
    if ($script:finished) { return }
    if ($script:page -eq 4) { $e.Cancel = $true; return }
    if ($script:page -le 3) {
        $what = if ($isUpdate) { 'MKei will not be updated' } else { 'MKei will not be installed' }
        $answer = Show-Message "Setup is not complete. If you exit now, $what.`r`n`r`nYou may run Setup again at another time to complete the installation.`r`n`r`nExit Setup?" 'YesNo' 'Question'
        if ($answer -ne 'Yes') { $e.Cancel = $true } else { $script:exitCode = 1 }
    }
})

Show-Page 0
[void]$form.ShowDialog()
exit $script:exitCode
