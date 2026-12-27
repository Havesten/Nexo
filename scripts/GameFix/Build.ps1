# Build the Nexo agent with JDK 21 or newer. The pinned upstream source is the ASM library.
param([string] $Jdk = $env:JAVA_HOME, [string] $AsmSource)
$ErrorActionPreference = 'Stop'
if (!$Jdk) { throw 'Set JAVA_HOME or pass -Jdk.' }
$out = (Resolve-Path "$PSScriptRoot/../../Nexo.Core/LaunchAssets").Path
$tmp = [IO.Directory]::CreateTempSubdirectory('NexoFix-')
try {
    $stage = $tmp.FullName
    if (!$AsmSource) {
        $AsmSource = Join-Path $stage 'asm-sources.jar'
        Invoke-WebRequest 'https://repo.maven.apache.org/maven2/org/ow2/asm/asm/9.9.1/asm-9.9.1-sources.jar' -OutFile $AsmSource
    }
    $source = (Resolve-Path -LiteralPath $AsmSource).Path
    if ((Get-FileHash -LiteralPath $source).Hash -ne '057E39AA1800B25BC8944846A376509990F49B7FE1E07192B1D6E48E1A780EB2') {
        throw 'Unexpected ASM source archive'
    }
    $asm = [IO.Directory]::CreateDirectory((Join-Path $stage 'asm')).FullName
    $zip = [IO.Compression.ZipFile]::OpenRead($source)
    try {
        foreach ($entry in $zip.Entries) {
            if ($entry.FullName -cnotmatch '^org/objectweb/asm/([A-Za-z]+\.java)$') { continue }
            $reader = [IO.StreamReader]::new($entry.Open())
            try {
                # Keep ASM isolated from the various versions on game and mod classpaths.
                $code = $reader.ReadToEnd().Replace('org.objectweb.asm', 'nexo.fix.asm').Replace('@Deprecated(forRemoval = false)', '@Deprecated')
                [IO.File]::WriteAllText((Join-Path $asm $Matches[1]), $code)
            } finally { $reader.Dispose() }
        }
    } finally { $zip.Dispose() }
    $classes = [IO.Directory]::CreateDirectory((Join-Path $stage 'classes')).FullName
    $sources = @(Get-ChildItem -LiteralPath $PSScriptRoot -Filter '*.java' -File | Sort-Object Name | ForEach-Object FullName)
    $sources += @(Get-ChildItem -LiteralPath $asm -Filter '*.java' -File | Sort-Object Name | ForEach-Object FullName)
    & "$Jdk/bin/javac.exe" --release 8 -Xlint:-options -g:none -encoding UTF-8 -d $classes @sources
    if ($LASTEXITCODE) { throw 'javac failed' }
    Copy-Item -LiteralPath "$out/asm-LICENSE.txt" -Destination "$classes/ASM-LICENSE.txt"
    [IO.File]::WriteAllLines("$stage/manifest", @('Manifest-Version: 1.0','Premain-Class: nexo.fix.AgentMain',''), [Text.Encoding]::ASCII)
    & "$Jdk/bin/jar.exe" --create --file "$stage/nexo-game-fix.jar" --manifest "$stage/manifest" --date=2026-01-01T00:00:00Z -C $classes nexo -C $classes ASM-LICENSE.txt
    if ($LASTEXITCODE) { throw 'jar failed' }
    & "$Jdk/bin/java.exe" "-javaagent:$stage/nexo-game-fix.jar=1,1,Player,default,," -version
    if ($LASTEXITCODE) { throw 'Agent smoke test failed' }
    Copy-Item -LiteralPath "$stage/nexo-game-fix.jar" -Destination $out -Force
    Get-FileHash -LiteralPath "$out/nexo-game-fix.jar"
} finally {
    if ($tmp.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $tmp.Name.StartsWith('NexoFix-')) {
        $tmp.Delete($true)
    }
}
