param(
    [string]$UnityExe = 'C:\Program Files\Unity\Hub\Editor\2021.3.28f1\Editor\Unity.exe',
    [string]$Managed = 'C:\Program Files (x86)\Steam\steamapps\common\TaleSpire\TaleSpire_Data\Managed'
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'obj/LightChecks'
$assets = Join-Path $project 'Assets'
$log = Join-Path $project 'check.log'
New-Item -ItemType Directory -Path $assets,"$project/Packages","$project/ProjectSettings" -Force | Out-Null
Copy-Item -LiteralPath "$repo/unity_shader_builder/ProjectSettings/ProjectVersion.txt" -Destination "$project/ProjectSettings" -Force
'{"dependencies":{"com.unity.modules.assetbundle":"1.0.0","com.unity.modules.physics":"1.0.0","com.unity.modules.animation":"1.0.0"}}' |
    Set-Content -LiteralPath "$project/Packages/manifest.json" -Encoding ASCII
Copy-Item -LiteralPath "$Managed/Newtonsoft.Json.dll","$PSScriptRoot/LightChecks.cs" -Destination $assets -Force
foreach ($file in @('Lighting/BoardLightStore','Lighting/LightEntry','Lighting/TorchFlicker',
        'Net/LightSyncSession','Net/PacketFraming','Rendering/ShadowCache','Rendering/BoardOccluderCapture',
        'Rendering/CubemapFaceCommands','Rendering/MiniatureCasters','Rendering/LightRenderer','Rendering/NativeLightRenderer')) {
    Copy-Item -LiteralPath "$repo/src/$file.cs" -Destination $assets -Force
}
Copy-Item -LiteralPath "$PSScriptRoot/BoardDouble.cs","$PSScriptRoot/RenderingChecks.cs" -Destination $assets -Force
Copy-Item -LiteralPath "$repo/assets/bundles/tsdynamiclights_shaders.bundle" -Destination "$project/check.bundle" -Force
$proc = Start-Process -FilePath $UnityExe -WindowStyle Hidden -ArgumentList @(
    '-batchmode','-force-d3d11','-projectPath',('"{0}"' -f $project),
    '-executeMethod','LightChecks.Run','-logFile',('"{0}"' -f $log)
) -PassThru
if (!$proc.WaitForExit(150000)) { throw "Unity timeout. See $log" }
Select-String -LiteralPath $log -Pattern '^DL |error CS|Exception:|^Error|^Graphics\.Copy|^Shader error' |
    ForEach-Object { $_.Line }
if ($proc.ExitCode -ne 0 -or !(Select-String -LiteralPath $log -Pattern '^DL PASS' -Quiet)) {
    throw "Light checks failed. See $log"
}
