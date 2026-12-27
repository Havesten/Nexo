# Build the Java 8-compatible bootstrap with JDK 21 or newer.
param([string] $Jdk = $env:JAVA_HOME)
$ErrorActionPreference = 'Stop'
if (!$Jdk) { throw 'Set JAVA_HOME or pass -Jdk.' }
$out = Join-Path $PSScriptRoot '../../Nexo.Core/LaunchAssets/nexo-java-launch.jar'
$tmp = [IO.Directory]::CreateTempSubdirectory('NexoJavaLaunch-')
try {
    & "$Jdk/bin/javac.exe" --release 8 -Xlint:-options -g:none -encoding UTF-8 -d $tmp.FullName "$PSScriptRoot/Main.java"
    if ($LASTEXITCODE) { throw 'javac failed' }
    & "$Jdk/bin/jar.exe" --create --file $out --main-class nexo.launch.Main --date=2026-01-01T00:00:00Z -C $tmp.FullName nexo
    if ($LASTEXITCODE) { throw 'jar failed' }
    Get-FileHash -LiteralPath $out
} finally {
    if ($tmp.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $tmp.Name.StartsWith('NexoJavaLaunch-')) {
        $tmp.Delete($true)
    }
}
