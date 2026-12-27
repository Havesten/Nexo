# Requires a JDK and the built-in game-fix.jar. No credentials, Minecraft server or external service.
param([string] $Jdk = $env:JAVA_HOME, [string] $LegacyJava = '')
$ErrorActionPreference = 'Stop'
$jar = (Resolve-Path "$PSScriptRoot/../../Nexo.Core/LaunchAssets/game-fix.jar").Path
$tmp = [IO.Directory]::CreateTempSubdirectory("NexoFixTest-")
try {
    $out = $tmp.FullName
    & "$Jdk/bin/javac.exe" --release 8 -Xlint:-options -encoding UTF-8 -cp $jar -d $out "$PSScriptRoot/test/Keyboard.java" "$PSScriptRoot/test/FixSmoke.java"
    if ($LASTEXITCODE) { throw 'Compiler failed' }
    $skin = Join-Path $out "skin test.png"
    $cape = Join-Path $out "披风.png"
    function ConvertTo-TexturePath([string] $Path) {
        return [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Path)).TrimEnd('=').Replace('+','-').Replace('/','_')
    }
    $flags = "1,1,Player,slim,$(ConvertTo-TexturePath $skin),$(ConvertTo-TexturePath $cape)"
    foreach ($java in @("$Jdk/bin/java.exe", $LegacyJava)) {
        if (!$java) { continue }
        & $java "-javaagent:$jar=$flags" '-Djava.awt.headless=true' -cp "$jar;$out" FixSmoke $skin $cape
        if ($LASTEXITCODE) { throw "Smoke test failed ($java)" }
        & $java "-javaagent:$jar=$flags,fallback" '-Djava.awt.headless=true' -cp "$jar;$out" FixSmoke $skin $cape fallback
        if ($LASTEXITCODE) { throw "Fallback smoke test failed ($java)" }
    }
} finally {
    if ($tmp.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $tmp.Name.StartsWith('NexoFixTest-')) {
        $tmp.Delete($true)
    }
}
