# Builds all three distribution packages under dist/:
#   1. dist/dotnet-fdd             (.NET 10 framework-dependent single-file)
#   2. dist/dotnet-self-contained  (.NET 10 self-contained compressed single-file)
#   3. dist/net48                  (.NET Framework 4.8 - runs on stock Win10/11)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\QuickVoice\QuickVoice.csproj'
$dist = Join-Path $root 'dist'
$fddOut = Join-Path $dist 'dotnet-fdd'
$scOut = Join-Path $dist 'dotnet-self-contained'
$net48Out = Join-Path $dist 'net48'

Set-Location $root

function Invoke-Dotnet([string[]]$ArgsList) {
    & dotnet @ArgsList
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($ArgsList -join ' ') failed with exit code $LASTEXITCODE"
    }
}

Write-Output "=== [1/3] Building .NET 10 framework-dependent single-file ==="
if (Test-Path $fddOut) { Remove-Item -Recurse -Force $fddOut }
Invoke-Dotnet @('publish', $project, '-c', 'Release', '-f', 'net10.0-windows', '-r', 'win-x64', '--self-contained', 'false',
    '-p:PublishSingleFile=true', '-p:DebugType=none', '-p:DebugSymbols=false', '-o', $fddOut)

Write-Output "`n=== [2/3] Building .NET 10 self-contained single-file ==="
if (Test-Path $scOut) { Remove-Item -Recurse -Force $scOut }
Invoke-Dotnet @('publish', $project, '-c', 'Release', '-f', 'net10.0-windows', '-r', 'win-x64', '--self-contained', 'true',
    '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true', '-p:DebugType=none', '-p:DebugSymbols=false', '-o', $scOut)

Write-Output "`n=== [3/3] Building .NET Framework 4.8 ==="
if (Test-Path $net48Out) { Remove-Item -Recurse -Force $net48Out }
Invoke-Dotnet @('build', $project, '-c', 'Release', '-f', 'net48', '-p:DebugType=none', '-p:DebugSymbols=false', '-o', $net48Out)

Write-Output "`n=== Package Summary ==="
foreach ($dir in @($fddOut, $scOut, $net48Out)) {
    $exe = Join-Path $dir 'QuickVoice.exe'
    $mb = [math]::Round((Get-Item $exe).Length / 1MB, 2)
    $kb = [math]::Round((Get-Item $exe).Length / 1KB, 1)
    Write-Output "$(Split-Path -Leaf $dir): QuickVoice.exe = ${kb} KB (${mb} MB)"
}
