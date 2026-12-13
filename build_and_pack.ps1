param(
    [switch]$RebuildShader,
    [switch]$Install,
    [switch]$Verify,
    [string]$UnityExe = 'C:\Program Files\Unity\Hub\Editor\2021.3.28f1\Editor\Unity.exe',
    [string]$GaleExe = 'C:\Program Files\Gale\gale.exe',
    [string]$Profile = 'ModDevMain'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csproj = Join-Path $root 'TSDynamicLights.csproj'
$pluginCs = Join-Path $root 'src/Plugin.cs'
$manifest = Join-Path $root 'thunderstore/manifest.json'
$toml = Join-Path $root 'thunderstore.toml'
$changelog = Join-Path $root 'CHANGELOG.md'
$bundle = Join-Path $root 'assets/bundles/tsdynamiclights_shaders.bundle'

# Single-source version sync check across .csproj, Plugin.cs, manifest.json, and thunderstore.toml
$metadata = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
$version = $metadata.version_number
$modName = $metadata.name
if ($modName -cne 'TSDynamicLights' -or $version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid package name or version.' }
if ($Profile -match '[\\/:*?"<>|]' -or $Profile -in @('.', '..') -or [string]::IsNullOrWhiteSpace($Profile)) {
    throw 'Expected a Gale profile name.'
}
$GaleProfileDir = Join-Path $env:APPDATA "com.kesomannen.gale\talespire\profiles\$Profile"
if ($metadata.description.Length -gt 250) { throw 'Thunderstore description exceeds 250 characters.' }
if (!(Select-String -LiteralPath $changelog -Pattern ("^## v" + [regex]::Escape($version) + "$") -Quiet)) {
    throw "CHANGELOG.md does not describe version $version."
}
[xml]$csprojXml = Get-Content -LiteralPath $csproj -Raw -Encoding UTF8
$csprojVersion = ($csprojXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if ($csprojVersion -ne $version) { throw "Version mismatch: .csproj ($csprojVersion) != manifest.json ($version)" }
$pluginText = Get-Content -LiteralPath $pluginCs -Raw -Encoding UTF8
if ($pluginText -notmatch ('Version\s*=\s*"' + [regex]::Escape($version) + '"')) {
    throw "Version mismatch: src/Plugin.cs does not match manifest.json ($version)"
}
$tomlText = Get-Content -LiteralPath $toml -Raw -Encoding UTF8
if ($tomlText -notmatch ('versionNumber\s*=\s*"' + [regex]::Escape($version) + '"') -or
    $tomlText -cnotmatch ('description\s*=\s*"' + [regex]::Escape($metadata.description) + '"')) {
    throw 'Version or description mismatch between thunderstore.toml and manifest.json.'
}

# A checkout changes write times. Compare normalized shader sources and the exact bundled bytes.
$project = Join-Path $root 'unity_shader_builder'
$stamp = "$bundle.sha256"
function Get-LightBundleStamp {
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $lines = foreach ($path in @(
            'Assets/Shaders/DynamicLights.shader', 'Assets/Shaders/DynamicLightsCull.compute',
            'Assets/Editor/BuildDynamicLightsBundle.cs', 'ProjectSettings/ProjectVersion.txt'
        )) {
            $src = [IO.File]::ReadAllText((Join-Path $project $path)).Replace("`r`n", "`n")
            $digest = [BitConverter]::ToString($sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($src))).Replace('-', '')
            "$digest  $path"
        }
        ($lines + "$((Get-FileHash -LiteralPath $bundle -Algorithm SHA256).Hash)  tsdynamiclights_shaders.bundle") -join "`n"
    }
    finally { $sha.Dispose() }
}

if ($RebuildShader -or !(Test-Path -LiteralPath $bundle) -or !(Test-Path -LiteralPath $stamp) -or
    [IO.File]::ReadAllText($stamp).Replace("`r`n", "`n").TrimEnd() -cne (Get-LightBundleStamp)) {
    $log = Join-Path $project 'lights-bundle.log'
    $editor = Start-Process -FilePath $UnityExe -ArgumentList (
        '-batchmode -force-d3d11 -quit -projectPath "' + $project +
        '" -executeMethod BuildDynamicLightsBundle.Build -logFile "' + $log + '"'
    ) -PassThru -WindowStyle Hidden
    if (-not $editor.WaitForExit(120000)) {
        $editor.Kill()
        throw "Unity shader build timed out. See $log"
    }
    if ($editor.ExitCode -ne 0 -or !(Test-Path -LiteralPath $bundle)) {
        if (Test-Path -LiteralPath $log) {
            Get-Content -LiteralPath $log -Tail 40 | Out-Host
        }
        throw "Unity shader build failed. See $log"
    }
    [IO.File]::WriteAllText($stamp, (Get-LightBundleStamp) + "`n", [Text.Encoding]::ASCII)
}

dotnet build $csproj -c Release --nologo "-p:GaleProfileDir=$GaleProfileDir"
if ($LASTEXITCODE -ne 0) { throw 'The Release build failed.' }

$dllFileName = "$modName.dll"
$dist = Join-Path $root 'dist'
New-Item -Path $dist -ItemType Directory -Force | Out-Null
$archive = Join-Path $dist ("$modName-$version.zip")
$dll = Join-Path $root "bin/Release/netstandard2.1/$dllFileName"
$assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes($dll))
$stream = $assembly.GetManifestResourceStream('TSDynamicLights.assets.bundles.tsdynamiclights_shaders.bundle')
if (!$stream) { throw 'Missing embedded shader bundle.' }
try {
    if ((Get-FileHash -InputStream $stream -Algorithm SHA256).Hash -ne (Get-FileHash -LiteralPath $bundle).Hash) {
        throw 'Stale embedded shader bundle.'
    }
}
finally { $stream.Dispose() }

if ($Verify) {
    & (Join-Path $root 'tests/verify.ps1') -UnityExe $UnityExe
    $gpuLog = Join-Path $project 'verify-gpu.log'
    $gpu = Start-Process -FilePath $UnityExe -WindowStyle Hidden -ArgumentList @(
        '-batchmode','-force-d3d11','-quit','-projectPath',('"{0}"' -f $project),
        '-executeMethod','VerifyDynamicLights.Run','-logFile',('"{0}"' -f $gpuLog)
    ) -PassThru
    if (!$gpu.WaitForExit(180000) -or $gpu.ExitCode -ne 0 -or
        !(Select-String -LiteralPath $gpuLog -Pattern '^Dynamic Lights GPU checks passed' -Quiet)) {
        throw "Shader verification failed. See $gpuLog"
    }
    Select-String -LiteralPath $gpuLog -Pattern '^Dynamic Lights .*passed' | ForEach-Object { $_.Line }
}

$temporary = Join-Path $dist ([Guid]::NewGuid().ToString('N') + '.tmp')

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
try {
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $manifest, 'manifest.json') | Out-Null
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $root 'README.md'), 'README.md') | Out-Null
    if (Test-Path -LiteralPath $changelog) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $changelog, 'CHANGELOG.md') | Out-Null
    }
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $root 'thunderstore/icon.png'), 'icon.png') | Out-Null
    if (Test-Path -LiteralPath (Join-Path $root 'LICENSE')) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $root 'LICENSE'), 'LICENSE') | Out-Null
    }
    if (Test-Path -LiteralPath (Join-Path $root 'THIRD-PARTY-NOTICES.md')) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $root 'THIRD-PARTY-NOTICES.md'), 'THIRD-PARTY-NOTICES.md') | Out-Null
    }
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $dll, "plugins/$dllFileName") | Out-Null
}
finally { $zip.Dispose() }
Move-Item -LiteralPath $temporary -Destination $archive -Force
Write-Host "Built $archive"

if ($Install) {
    if (Get-Process -Name 'TaleSpire' -ErrorAction SilentlyContinue) {
        throw 'Close TaleSpire before installing the package in Gale.'
    }
    if (!(Test-Path -LiteralPath $GaleExe -PathType Leaf)) { throw "Gale not found at $GaleExe" }
    $GalePluginsDir = Join-Path $GaleProfileDir 'BepInEx\plugins'
    $LegacyDir = Join-Path $GalePluginsDir "LocalDev-$modName"
    # Preserve local edits and disable only a legacy duplicate DLL.
    $legacyDll = Join-Path $LegacyDir $dllFileName
    if (Test-Path -LiteralPath $legacyDll -PathType Leaf) {
        $legacy = Get-Item -LiteralPath $LegacyDir -Force
        $plugins = Get-Item -LiteralPath $GalePluginsDir
        if ($legacy.Parent.FullName -ne $plugins.FullName -or $legacy.Name -ne 'LocalDev-TSDynamicLights' -or
            ($legacy.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw "Unexpected legacy plugin location $LegacyDir"
        }
        Rename-Item -LiteralPath $legacyDll -NewName "$dllFileName.disabled"
    }

    $galeRunning = $null -ne (Get-Process -Name 'gale' -ErrorAction SilentlyContinue)
    $argList = @('--game', 'talespire', '--profile', "`"$Profile`"", '--install', "`"$archive`"")
    if (-not $galeRunning) { $argList += '--no-gui' }

    $proc = Start-Process -FilePath $GaleExe -ArgumentList ($argList -join ' ') -PassThru -WindowStyle Hidden
    $installedDir = Join-Path $GalePluginsDir $modName
    $installedDll = Join-Path $installedDir $dllFileName
    $installedManifest = Join-Path $installedDir 'manifest.json'
    $expectedHash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash

    $verified = $false
    try {
        if (-not $galeRunning) {
            if (-not $proc.WaitForExit(20000)) { throw 'Gale CLI timed out.' }
            if ($proc.ExitCode -ne 0) { throw "Gale CLI exited with code $($proc.ExitCode)." }
        }
        for ($attempt = 0; $attempt -lt 60; ++$attempt) {
            if ((Test-Path -LiteralPath $installedDll) -and (Test-Path -LiteralPath $installedManifest)) {
                $m = Get-Content -LiteralPath $installedManifest -Raw -Encoding UTF8 | ConvertFrom-Json
                $h = (Get-FileHash -LiteralPath $installedDll -Algorithm SHA256 -ErrorAction SilentlyContinue).Hash
                if ($m.name -ceq $modName -and $m.version_number -eq $version -and $h -eq $expectedHash) {
                    $verified = $true
                    break
                }
            }
            Start-Sleep -Milliseconds 250
        }
    }
    finally {
        if ($galeRunning -and -not $proc.HasExited) {
            Start-Sleep -Milliseconds 400
            try { $proc.Kill() } catch { }
        }
    }
    if (-not $verified) {
        throw "Gale profile '$Profile' did not update '$installedDll' to v$version ($expectedHash)."
    }
    Write-Host "Verified installation in Gale $Profile ($installedDll, SHA256=$expectedHash)"
}
