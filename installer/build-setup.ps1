$ErrorActionPreference = 'Stop'

$root = Split-Path -Parent $PSScriptRoot
$project = [xml](Get-Content -Raw (Join-Path $root 'MKei.csproj'))
$version = $project.Project.PropertyGroup.Version
$exe = Join-Path $root "releases\MKei $version.exe"
$driver = Join-Path $PSScriptRoot 'drivers\VBCABLE_Driver_Pack46.zip'
$uninstaller = Join-Path $PSScriptRoot 'Uninstall.ps1'
$expectedDriverHash = 'BC44E8974191A5A2427D6C979E2DAB08DBB09925F3F435DFA2F0BA3E45B6EB90'
$iexpress = Join-Path $env:WINDIR 'System32\iexpress.exe'
$stage = Join-Path $root "obj\setup-stage-$version"
$setup = Join-Path $stage 'MKeiSetup.exe'
$releaseSetup = Join-Path $root "releases\MKei $version Setup.exe"

if (-not (Test-Path $exe)) { throw "Build the versioned app first: $exe" }
if ((Get-Item $exe).VersionInfo.FileVersion -notlike "$version.*") { throw "The app executable is not version $version." }
if (-not (Test-Path $driver)) { throw "Required driver package is missing: $driver" }
if (-not (Test-Path $uninstaller)) { throw "Uninstaller script is missing: $uninstaller" }
if ((Get-FileHash -Algorithm SHA256 $driver).Hash -ne $expectedDriverHash) { throw 'The VB-CABLE package hash does not match the official Pack 46 archive.' }
if (-not (Test-Path $iexpress)) { throw 'Windows IExpress is required to build the setup executable.' }

if (Test-Path $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Path $stage | Out-Null
$shortStage = (& $env:ComSpec /d /c "for %I in (`"$stage`") do @echo %~sI").Trim()
if (-not $shortStage -or $shortStage.Contains(' ')) { throw 'Could not resolve a space-free build path for Windows IExpress.' }
Copy-Item -LiteralPath $exe -Destination (Join-Path $stage 'MKei.exe')
Copy-Item -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.txt') -Destination $stage
Copy-Item -LiteralPath $driver -Destination $stage
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Setup.ps1') -Destination $stage
Copy-Item -LiteralPath $uninstaller -Destination $stage

$sed = @"
[Version]
Class=IEXPRESS
SEDVersion=3
[Options]
PackagePurpose=InstallApp
ShowInstallProgramWindow=0
HideExtractAnimation=1
UseLongFileName=1
InsideCompressed=1
CAB_FixedSize=0
CAB_ResvCodeSigning=0
RebootMode=N
InstallPrompt=%InstallPrompt%
DisplayLicense=%DisplayLicense%
FinishMessage=%FinishMessage%
TargetName=%TargetName%
FriendlyName=%FriendlyName%
AppLaunched=%AppLaunched%
PostInstallCmd=%PostInstallCmd%
AdminQuietInstCmd=%AdminQuietInstCmd%
UserQuietInstCmd=%UserQuietInstCmd%
SourceFiles=SourceFiles
[Strings]
InstallPrompt=Install MKei $($version)?
DisplayLicense=$shortStage\THIRD-PARTY-NOTICES.txt
FinishMessage=
TargetName=$shortStage\MKeiSetup.exe
FriendlyName=MKei-$version-Setup
AppLaunched=powershell.exe -NoProfile -ExecutionPolicy Bypass -File Setup.ps1
PostInstallCmd=<None>
AdminQuietInstCmd=
UserQuietInstCmd=
FILE0="MKei.exe"
FILE1="THIRD-PARTY-NOTICES.txt"
FILE2="VBCABLE_Driver_Pack46.zip"
FILE3="Setup.ps1"
FILE4="Uninstall.ps1"
[SourceFiles]
SourceFiles0=$shortStage
[SourceFiles0]
%FILE0%=
%FILE1%=
%FILE2%=
%FILE3%=
%FILE4%=
"@
$sedPath = Join-Path $stage 'MKeiSetup.sed'
Set-Content -LiteralPath $sedPath -Value $sed -Encoding ascii
$process = Start-Process -FilePath $iexpress -ArgumentList '/N /Q MKeiSetup.sed' -WorkingDirectory $stage -Wait -PassThru
if ($process.ExitCode -ne 0 -or -not (Test-Path $setup)) { throw "IExpress failed to create $setup (exit $($process.ExitCode))." }
Copy-Item -LiteralPath $setup -Destination $releaseSetup -Force
Write-Host "Setup created: $releaseSetup"
