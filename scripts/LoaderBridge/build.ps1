# Rebuild only when LoaderBridge.java changes. Normal .NET builds use the embedded jar.
param([string] $JavaHome = $env:JAVA_HOME)
$ErrorActionPreference = 'Stop'
$javac = if ($JavaHome) { Join-Path $JavaHome 'bin\javac.exe' } else { 'javac.exe' }
$jar = if ($JavaHome) { Join-Path $JavaHome 'bin\jar.exe' } else { 'jar.exe' }
$classes = Join-Path ([IO.Path]::GetTempPath()) ('NexoBridge-' + [Guid]::NewGuid().ToString('N'))
$source = Join-Path $PSScriptRoot 'LoaderBridge.java'
$target = Join-Path $PSScriptRoot '..\..\Nexo.Core\LaunchAssets\loader-bridge.jar'
New-Item -ItemType Directory -Path $classes | Out-Null
try {
    & $javac --release 8 -g:none -encoding UTF-8 -d $classes $source
    if ($LASTEXITCODE -ne 0) { throw 'Loader bridge compilation failed' }
    & $jar --create --no-manifest --date=2025-01-01T00:00:00Z --file $target -C $classes nexo/install/LoaderBridge.class
    if ($LASTEXITCODE -ne 0) { throw 'Loader bridge packaging failed' }
    (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash
} finally {
    $path = (Resolve-Path -LiteralPath $classes).Path
    if ([IO.Path]::GetDirectoryName($path) -eq [IO.Path]::GetTempPath().TrimEnd('\') -and
        [IO.Path]::GetFileName($path) -match '^NexoBridge-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $path -Recurse -Force
    }
}
