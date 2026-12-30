[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path ([Environment]::GetFolderPath('Desktop')) 'HanLin-ToDo'),
    [string]$DotNet = 'dotnet',
    [string]$StagingDirectory,
    [switch]$BuildOnly,
    [switch]$SkipLaunch
)

$ErrorActionPreference = 'Stop'
$project = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..\src\HanLin.ToDo\HanLin.ToDo.csproj'))
if (-not $StagingDirectory) {
    $StagingDirectory = Join-Path ([IO.Path]::GetTempPath()) 'HanLin-build\ToDo\publish'
}
$stagingPath = [IO.Path]::GetFullPath($StagingDirectory)
$outputPath = [IO.Path]::GetFullPath($OutputDirectory)
if ($stagingPath.TrimEnd('\', '/') -eq $outputPath.TrimEnd('\', '/')) {
    throw 'Use a staging directory separate from the installed executable.'
}

$tempRoot = [IO.Path]::GetTempPath()
$buildName = 'HanLin-ToDo-build-' + [Guid]::NewGuid().ToString('N')
$artifacts = New-Item -ItemType Directory -Path (Join-Path $tempRoot $buildName)
# Keep ReadyToRun assemblies directly mappable. Inno Setup compresses the download.
$publishArgs = @(
    'publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true'
    '-p:PublishSingleFile=true', '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:PublishReadyToRun=true'
    '-p:EnableCompressionInSingleFile=false', '-p:DebugType=none', '-p:DebugSymbols=false'
    '-warnaserror', '--nologo', '--artifacts-path', $artifacts.FullName, '-o', $stagingPath
)
try {
    & $DotNet @publishArgs
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE."
    }
}
finally {
    $owned = Get-Item -LiteralPath $artifacts.FullName -Force
    if ($owned.Parent.FullName -ieq (Resolve-Path -LiteralPath $tempRoot).Path.TrimEnd('\') -and
        $owned.Name -ceq $buildName -and !($owned.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        !(Get-ChildItem -LiteralPath $owned.FullName -Recurse -Force -Attributes ReparsePoint)) {
        Remove-Item -LiteralPath $owned.FullName -Recurse -Force
    }
}

$packedExe = Join-Path $stagingPath 'HanLin-ToDo.exe'
if ($BuildOnly) {
    Get-Item -LiteralPath $packedExe
    return
}

$sourceRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$localUpdater = Join-Path $sourceRoot 'Update-HanLin.ps1'
$desktopTarget = Join-Path (Split-Path -Parent $sourceRoot) 'HanLin-ToDo'
if ((Test-Path -LiteralPath $localUpdater -PathType Leaf) -and $outputPath.TrimEnd('\','/') -ieq $desktopTarget) {
    $expected = (Get-FileHash -LiteralPath $packedExe).Hash
    & $localUpdater -App ToDo -BuiltPath $packedExe -ExpectedSha256 $expected -SkipLaunch:$SkipLaunch
    return
}

$processName = 'HanLin-ToDo'
$destination = Join-Path $outputPath 'HanLin-ToDo.exe'
$running = Get-Process -Name $processName -ErrorAction SilentlyContinue | Where-Object Path -EQ $destination
if ($running) { throw "Close the running target before updating: $destination" }

$packedHash = (Get-FileHash -LiteralPath $packedExe -Algorithm SHA256).Hash
[void][IO.Directory]::CreateDirectory($outputPath)
$tempExe = Join-Path $outputPath ('.hanlin-publish-' + [Guid]::NewGuid().ToString('N') + '.tmp')
$previous = $tempExe + '.previous'
try {
    [IO.File]::Copy($packedExe, $tempExe)
    if ((Get-FileHash -LiteralPath $tempExe -Algorithm SHA256).Hash -ne $packedHash) {
        throw 'The staged executable checksum does not match the build.'
    }
    if ([IO.File]::Exists($destination)) {
        [IO.File]::Replace($tempExe, $destination, $previous)
    }
    else {
        [IO.File]::Move($tempExe, $destination)
    }
}
finally {
    if ([IO.File]::Exists($tempExe)) {
        Remove-Item -LiteralPath $tempExe
    }
}

try {
    $installedHash = (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash
    if ($installedHash -ne $packedHash) {
        throw 'The installed executable checksum does not match the build.'
    }
}
catch {
    if ([IO.File]::Exists($previous)) {
        [IO.File]::Replace($previous, $destination, [NullString]::Value)
    }
    throw
}
[IO.File]::Delete($previous)
if (-not $SkipLaunch) {
    Start-Process -FilePath $destination
}

[pscustomobject]@{
    Path = $destination
    Size = (Get-Item -LiteralPath $destination).Length
    SHA256 = $installedHash
    Launched = (-not $SkipLaunch)
}
