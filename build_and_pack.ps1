param(
    [switch]$RebuildShader,
    [switch]$Install,
    [string]$UnityExe = 'C:\Program Files\Unity\Hub\Editor\2021.3.28f1\Editor\Unity.exe',
    [string]$GaleExe = 'C:\Program Files\Gale\gale.exe',
    [string]$Profile = 'ModDevMain'
)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$bundle = Join-Path $root 'assets/bundles/tsdynamiclights_shaders.bundle'
if ($RebuildShader -or !(Test-Path -LiteralPath $bundle)) {
    $project = Join-Path $root 'unity_shader_builder'
    $log = Join-Path $project 'lights-bundle.log'
    $editor = Start-Process -FilePath $UnityExe -ArgumentList (
        '-batchmode -nographics -quit -projectPath "' + $project +
        '" -executeMethod BuildDynamicLightsBundle.Build -logFile "' + $log + '"'
    ) -PassThru -WindowStyle Hidden
    if (-not $editor.WaitForExit(120000)) {
        $editor.Kill()
        throw "Unity shader build timed out. See $log"
    }
    if ($editor.ExitCode -ne 0 -or !(Test-Path -LiteralPath $bundle)) {
        throw "Unity shader build failed. See $log"
    }
}

dotnet build (Join-Path $root 'TSDynamicLights.csproj') -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'The Release build failed.' }

$manifest = Join-Path $root 'thunderstore/manifest.json'
$metadata = Get-Content -LiteralPath $manifest -Raw -Encoding UTF8 | ConvertFrom-Json
$modName = $metadata.name
$dllFileName = "$modName.dll"
$dist = Join-Path $root 'dist'
New-Item -Path $dist -ItemType Directory -Force | Out-Null
$archive = Join-Path $dist ("LocalDev-" + $modName + '-' + $metadata.version_number + '.zip')
$dll = Join-Path $root "bin/Release/netstandard2.1/$dllFileName"
$temporary = Join-Path $dist ([Guid]::NewGuid().ToString('N') + '.tmp')

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [IO.Compression.ZipFile]::Open($temporary, [IO.Compression.ZipArchiveMode]::Create)
try {
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $manifest, 'manifest.json') | Out-Null
    [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, (Join-Path $root 'README.md'), 'README.md') | Out-Null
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
    $argsText = '--game talespire --profile "' + $Profile + '" --install "' + $archive + '"'
    if (-not (Get-Process -Name gale -ErrorAction SilentlyContinue)) { $argsText += ' --no-gui' }
    $null = Start-Process -FilePath $GaleExe -ArgumentList $argsText -PassThru -WindowStyle Hidden
    $installed = Join-Path $env:APPDATA "com.kesomannen.gale/talespire/profiles/$Profile/BepInEx/plugins/$modName/$dllFileName"
    $expected = (Get-FileHash -LiteralPath $dll).Hash
    for ($attempt = 0; $attempt -lt 60; ++$attempt) {
        if ((Test-Path -LiteralPath $installed) -and
            (Get-FileHash -LiteralPath $installed -ErrorAction SilentlyContinue).Hash -eq $expected) {
            Write-Host "Verified installation in Gale $Profile ($installed)"
            return
        }
        Start-Sleep -Milliseconds 250
    }
    throw "Gale did not install the expected DLL in $Profile"
}
