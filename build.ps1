$ErrorActionPreference = 'Stop'

$projName = 'MKei'
$projectPath = Join-Path $PSScriptRoot "$projName.csproj"
$project = [xml](Get-Content -Raw $projectPath)
$releaseVersion = $project.Project.PropertyGroup.Version
$publishDir = Join-Path $PSScriptRoot 'publish'
$releaseDir = Join-Path $PSScriptRoot 'releases'

if (-not (Test-Path $projectPath)) {
    throw "Project file not found: $projectPath"
}

& dotnet publish $projectPath -c Release -r win-x64 `
    -p:PublishSingleFile=true `
    -p:IncludeAllContentForSelfExtract=true `
    -p:PublishTrimmed=false `
    --self-contained true `
    -o $publishDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

$publishedExe = Join-Path $publishDir "$projName.exe"
if (-not (Test-Path $publishedExe)) {
    throw "Published executable not found: $publishedExe"
}

New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null
$releaseExe = Join-Path $releaseDir "$projName $releaseVersion.exe"
Copy-Item $publishedExe $releaseExe

Write-Host "Build complete. Executable: $publishedExe"
Write-Host "Build archive: $releaseExe"
