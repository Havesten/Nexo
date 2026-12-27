param([string] $Jdk = $env:JAVA_HOME, [string] $LegacyJava = '')
$ErrorActionPreference = 'Stop'
if (!$Jdk) { throw 'Set JAVA_HOME or pass -Jdk.' }
$jar = (Resolve-Path "$PSScriptRoot/../../Nexo.Core/LaunchAssets/nexo-game-fix.jar").Path
$tmp = [IO.Directory]::CreateTempSubdirectory('NexoFixTest-')
try {
    $out = $tmp.FullName
    $sources = @(Get-ChildItem -LiteralPath "$PSScriptRoot/test" -Filter '*.java' -File | ForEach-Object FullName)
    & "$Jdk/bin/javac.exe" --release 8 -Xlint:-options -encoding UTF-8 -cp $jar -d $out @sources
    if ($LASTEXITCODE) { throw 'Compiler failed' }
    $skin = Join-Path $out 'skin test.png'
    $cape = Join-Path $out '披风.png'
    $java = "$Jdk/bin/java.exe"
    & $java '-Djava.awt.headless=true' -cp "$jar;$out" FixSmoke create $skin $cape
    if ($LASTEXITCODE) { throw 'Could not create test textures' }
    function ConvertTo-TexturePath([string] $Path) {
        return [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($Path)).TrimEnd('=').Replace('+','-').Replace('/','_')
    }
    $flags = "1,1,Player,slim,$(ConvertTo-TexturePath $skin),$(ConvertTo-TexturePath $cape)"
    foreach ($runtime in @($java, $LegacyJava)) {
        if (!$runtime) { continue }
        & $runtime "-javaagent:$jar=$flags" '-Djava.awt.headless=true' -cp "$jar;$out" FixSmoke override
        if ($LASTEXITCODE) { throw "Smoke test failed ($runtime)" }
        & $runtime "-javaagent:$jar=$flags,fallback" '-Djava.awt.headless=true' -cp "$jar;$out" FixSmoke fallback
        if ($LASTEXITCODE) { throw "Fallback smoke test failed ($runtime)" }
    }
} finally {
    if ($tmp.Parent.FullName -eq [IO.Path]::TrimEndingDirectorySeparator([IO.Path]::GetTempPath()) -and $tmp.Name.StartsWith('NexoFixTest-')) {
        $tmp.Delete($true)
    }
}
