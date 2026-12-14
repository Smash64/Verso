[CmdletBinding()]
param(
    [string]$DotNet = 'dotnet',
    [string]$OutputRoot = (Join-Path $PSScriptRoot 'artifacts'),
    [string]$RestoreSource
)

$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'src/Verso.App/Verso.App.csproj'
$props = [xml](Get-Content -LiteralPath (Join-Path $PSScriptRoot 'Directory.Build.props') -Raw)
$name = "Verso-$($props.Project.PropertyGroup.Version)-win-x64"
$output = [IO.Directory]::CreateDirectory($OutputRoot).FullName
$stage = [IO.Directory]::CreateDirectory((Join-Path $output ('.publish-' + [Guid]::NewGuid().ToString('N')))).FullName
$argsCommon = @(
    'publish', $project, '-c', 'Release', '-r', 'win-x64', '-m:1',
    # Keep RID-specific binaries and intermediate WPF files inside this release's staging area.
    '--artifacts-path', (Join-Path $stage 'build'),
    '-p:UseSharedCompilation=false', '-p:DebugSymbols=false', '-p:DebugType=None'
)
if ($RestoreSource) {
    $argsCommon += "-p:RestoreSources=$RestoreSource"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$cleanup = $true
try {
    # Both builds retain the same language resources, native rendering and WPF reflection support.
    foreach ($edition in @('shared', 'portable')) {
        $selfContained = if ($edition -eq 'portable') { 'true' } else { 'false' }
        $directory = Join-Path $stage $edition
        & $DotNet @argsCommon --self-contained $selfContained -o $directory
        if ($LASTEXITCODE -ne 0) { throw "Publishing $edition failed with exit code $LASTEXITCODE." }
        $archiveName = if ($edition -eq 'shared') { "$name.zip" } else { "$name-portable.zip" }
        [IO.Compression.ZipFile]::CreateFromDirectory(
            $directory, (Join-Path $stage $archiveName), [IO.Compression.CompressionLevel]::Optimal, $false)
    }

    $clientDir = [IO.Directory]::CreateDirectory((Join-Path $output $name)).FullName
    $files = @(Get-ChildItem -LiteralPath (Join-Path $stage 'shared') -File) +
             @(Get-ChildItem -LiteralPath $stage -Filter '*.zip' -File)
    $committed = [Collections.Generic.Stack[string]]::new()
    try {
        foreach ($file in $files) {
            $destination = if ($file.Extension -eq '.zip') { $output } else { $clientDir }
            $target = Join-Path $destination $file.Name
            if ([IO.File]::Exists($target)) {
                [IO.File]::Replace($file.FullName, $target, (Join-Path $stage ($file.Name + '.previous')))
            } else {
                [IO.File]::Move($file.FullName, $target)
            }
            $committed.Push($target)
        }
    } catch {
        # Retain recovery files if Windows also rejects a rollback (e.g. a newly locked file).
        $cleanup = $false
        foreach ($target in $committed) {
            $backup = Join-Path $stage ([IO.Path]::GetFileName($target) + '.previous')
            if ([IO.File]::Exists($backup)) {
                [IO.File]::Replace($backup, $target, [NullString]::Value)
            } else {
                [IO.File]::Delete($target)
            }
        }
        $cleanup = $true
        throw
    }
    Get-Item -LiteralPath (Join-Path $clientDir 'Verso.exe'), (Join-Path $output "$name.zip"), (Join-Path $output "$name-portable.zip")
} finally {
    if ($cleanup -and [IO.Path]::GetDirectoryName($stage) -eq $output -and
        [IO.Path]::GetFileName($stage) -match '^\.publish-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $stage -Recurse -Force
    }
}
