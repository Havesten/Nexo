[CmdletBinding()]
param(
    [ValidateSet('win-x64', 'win-arm64')]
    [string] $Runtime = 'win-x64',
    [string] $OutputRoot,
    [string] $NexoPublicClientId,
    [switch] $SkipTests
)

$ErrorActionPreference = 'Stop'
$nexoRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).Path
if (!$OutputRoot) { $OutputRoot = Join-Path $nexoRoot 'artifact' }
$workspaceRoot = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputRoot)
$output = [IO.Directory]::CreateDirectory($workspaceRoot)
if ($output.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Output root must not be a link.' }
$relative = "nexo-open-$Runtime"
if ($NexoPublicClientId -and $NexoPublicClientId -notmatch '^[A-Za-z0-9._-]{1,128}$') {
    throw 'Invalid public client ID.'
}
if (!$SkipTests) {
    dotnet test (Join-Path $nexoRoot 'Nexo.Tests/Nexo.Tests.csproj') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Nexo Open tests failed.' }
}

# Users can run the portable launcher directly from this folder. Never clear it.
$publishDirectory = $workspaceRoot
foreach ($part in $relative.Split('\')) {
    $publishDirectory = Join-Path $publishDirectory $part
    $folder = [IO.Directory]::CreateDirectory($publishDirectory)
    if ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw "Publish directory must not be a link: $publishDirectory"
    }
}
$destination = Join-Path $publishDirectory 'Nexo.exe'
$stage = Join-Path $publishDirectory ('.publish-' + [Guid]::NewGuid().ToString('N'))
$stagingDirectory = New-Item -ItemType Directory -Path $stage
$staged = Join-Path $stage 'Nexo.exe'
$backup = Join-Path $stage 'old.exe'
$verified = $false
$project = Join-Path $nexoRoot 'Nexo.Desktop\Nexo.Desktop.csproj'
try {
    # The SDK only supports assembly compression when it also bundles the runtime.
    $publishArgs = @(
        'publish', $project, '-c', 'Release', '-r', $runtime,
        '--self-contained', 'false', '-o', $stage,
        '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=false',
        '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:PublishReadyToRun=false',
        '-p:PublishTrimmed=false', '-p:DebugType=none', "-p:NexoPublicClientId=$NexoPublicClientId"
    )
    dotnet @publishArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Nexo Open publish failed with exit code $LASTEXITCODE" }

    $outputs = @(Get-ChildItem -LiteralPath $stage -Force)
    if ($outputs.Count -ne 1 -or $outputs[0].Name -cne 'Nexo.exe' -or $outputs[0].PSIsContainer -or
        $outputs[0].Length -eq 0 -or ($outputs[0].Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Expected exactly one Nexo.exe. Found: $($outputs.Name -join ', ')"
    }
    $expected = (Get-FileHash -LiteralPath $staged -Algorithm SHA256).Hash
    if (Test-Path -LiteralPath $destination) {
        $target = Get-Item -LiteralPath $destination -Force
        if ($target.PSIsContainer -or ($target.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Refusing to replace a directory or link: $destination"
        }
        [IO.File]::Replace($staged, $destination, $backup)
    } else {
        [IO.File]::Move($staged, $destination)
    }
    try {
        if ((Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $expected) {
            throw "Published executable failed verification: $destination"
        }
        $verified = $true
    }
    catch {
        if (Test-Path -LiteralPath $backup -PathType Leaf) {
            [IO.File]::Replace($backup, $destination, $staged)
        }
        throw
    }
    $hashPath = Join-Path $workspaceRoot "nexo-open-$Runtime.sha256"
    if ((Test-Path -LiteralPath $hashPath) -and ((Get-Item -LiteralPath $hashPath -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Invalid checksum path.'
    }
    [IO.File]::WriteAllText($hashPath, "$($expected.ToLowerInvariant())  $relative/Nexo.exe`n", [Text.Encoding]::ASCII)
    Write-Host "[OK] $destination ($((Get-Item -LiteralPath $destination).Length) bytes)"
    Write-Host "[OK] SHA-256 $expected"
}
finally {
    # Only remove files created by this invocation. Preserve unrelated files and subdirectories.
    $stagingDirectory.Refresh()
    if ($stagingDirectory.Exists -and !($stagingDirectory.Attributes -band [IO.FileAttributes]::ReparsePoint) -and
        $stagingDirectory.Parent.FullName -eq $publishDirectory -and $stagingDirectory.Name -match '^\.publish-[a-f0-9]{32}$') {
        foreach ($name in 'Nexo.exe', 'old.exe') {
            if ($name -eq 'old.exe' -and !$verified) { continue }
            $generated = Join-Path $stage $name
            if (Test-Path -LiteralPath $generated -PathType Leaf) {
                try { [IO.File]::Delete($generated) }
                catch {
                    # A running portable copy can still map the previous executable after Replace.
                    # Never touch the live process. Keep only the verified backup outside the release.
                    if (!$verified -or $name -ne 'old.exe') { throw }
                    $saved = Join-Path ([IO.Path]::GetTempPath()) ('NexoOpen-previous-' + [Guid]::NewGuid().ToString('N') + '.bak')
                    [IO.File]::Move($generated, $saved)
                    Write-Host "Previous executable still in use. Backup: $saved"
                }
            }
        }
        if (!(Get-ChildItem -LiteralPath $stage -Force)) { Remove-Item -LiteralPath $stage }
    }
}
