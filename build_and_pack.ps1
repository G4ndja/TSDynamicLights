param(
    [switch]$RebuildShader,
    [switch]$Install,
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
[xml]$csprojXml = Get-Content -LiteralPath $csproj -Raw -Encoding UTF8
$csprojVersion = ($csprojXml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1)
if ($csprojVersion -ne $version) { throw "Version mismatch: .csproj ($csprojVersion) != manifest.json ($version)" }
$pluginText = Get-Content -LiteralPath $pluginCs -Raw -Encoding UTF8
if ($pluginText -notmatch ('Version\s*=\s*"' + [regex]::Escape($version) + '"')) {
    throw "Version mismatch: src/Plugin.cs does not match manifest.json ($version)"
}
if (Test-Path -LiteralPath $toml) {
    $tomlText = Get-Content -LiteralPath $toml -Raw -Encoding UTF8
    if ($tomlText -notmatch ('versionNumber\s*=\s*"' + [regex]::Escape($version) + '"')) {
        throw "Version mismatch: thunderstore.toml does not match manifest.json ($version)"
    }
}

if ($RebuildShader -or !(Test-Path -LiteralPath $bundle)) {
    $project = Join-Path $root 'unity_shader_builder'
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
}

dotnet build $csproj -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'The Release build failed.' }

$dllFileName = "$modName.dll"
$dist = Join-Path $root 'dist'
New-Item -Path $dist -ItemType Directory -Force | Out-Null
$archive = Join-Path $dist ("$modName-$version.zip")
$dll = Join-Path $root "bin/Release/netstandard2.1/$dllFileName"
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
    $GaleProfileDir = Join-Path $env:APPDATA "com.kesomannen.gale\talespire\profiles\$Profile"
    $GalePluginsDir = Join-Path $GaleProfileDir 'BepInEx\plugins'
    $LegacyDir = Join-Path $GalePluginsDir "LocalDev-$modName"
    if (Test-Path -LiteralPath $LegacyDir) {
        Remove-Item -LiteralPath $LegacyDir -Recurse -Force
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
                if ($m.version_number -eq $version -and $h -eq $expectedHash) {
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
