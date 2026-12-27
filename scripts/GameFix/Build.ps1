# Rebuild only when changing the adapter. Upstream input: assets/launcher-agent.jar
# from https://github.com/bi-software/b-launcher. Use JDK 21 and PowerShell 7.
param([Parameter(Mandatory)][string] $Agent, [string] $Jdk = $env:JAVA_HOME)
$ErrorActionPreference = 'Stop'
$source = (Resolve-Path -LiteralPath $Agent).Path
if ((Get-FileHash -LiteralPath $source).Hash -ne '849EFA891F2A1CF1EACB4CB27DDED9B76D537C1C18129CC2AB64716D9C8CBC78') {
    throw 'Unexpected agent version'
}
$out = (Resolve-Path "$PSScriptRoot/../../Nexo.Core/LaunchAssets").Path
$tmp = [IO.Directory]::CreateTempSubdirectory('NexoFix-')
try {
    $stage = $tmp.FullName
    & "$Jdk/bin/javac.exe" --release 8 -Xlint:-options -g:none -encoding UTF-8 -cp $source -d $stage "$PSScriptRoot/AgentMain.java" "$PSScriptRoot/Bridge.java"
    if ($LASTEXITCODE) { throw 'javac failed' }
    $zip = [IO.Compression.ZipFile]::OpenRead($source)
    try {
        $allow = '^(AgentConfig(\$\w+)?|Log|lib/asm/[\w$/]+|skin/[\w$]+|util/[\w$]+|hook/(SkinHooks|InputHooks|LegacyHooks)|transform/(Asm|ClassPatch|AgentTransformer|patch/(Log4jPatch|LwjglInputPatch|AuthlibPatch|LegacySkinUrlPatch)))\.class$'
        foreach ($entry in $zip.Entries) {
            if (!$entry.FullName.StartsWith('cn/cubk/launcheragent/')) { continue }
            if ($entry.FullName.Substring('cn/cubk/launcheragent/'.Length) -cnotmatch $allow) { continue }
            $file = Join-Path $stage $entry.FullName
            [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($file))
            [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $file)
        }
    } finally { $zip.Dispose() }
    Copy-Item -LiteralPath "$out/game-fix-LICENSE.txt" -Destination "$stage/LICENSE.txt"
    [IO.File]::WriteAllLines("$stage/manifest", @('Manifest-Version: 1.0','Premain-Class: cn.cubk.launcheragent.AgentMain',''), [Text.Encoding]::ASCII)
    & "$Jdk/bin/jar.exe" --create --file "$stage/game-fix.jar" --manifest "$stage/manifest" --date=2026-01-01T00:00:00Z -C $stage cn -C $stage LICENSE.txt
    if ($LASTEXITCODE) { throw 'jar failed' }
    & "$Jdk/bin/java.exe" "-javaagent:$stage/game-fix.jar=1,1,Player,default,," -version
    if ($LASTEXITCODE) { throw 'Agent smoke test failed' }
    Copy-Item -LiteralPath "$stage/game-fix.jar" -Destination "$out/game-fix.jar" -Force
    Get-FileHash -LiteralPath "$out/game-fix.jar"
} finally {
    if ($tmp.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $tmp.Name.StartsWith('NexoFix-')) {
        $tmp.Delete($true)
    }
}
