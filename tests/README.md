# Verifying TSDynamicLights

Use PowerShell on Windows with a licensed Unity 2021.3.28f1 editor, a D3D11 device and the game's managed assemblies. From the repository root, run `./build_and_pack.ps1 -Verify` to build the Release DLL, check the embedded shader bundle, run both Unity suites and package the ZIP. Use `-Install` only to import into Gale after testing. The build checks shader inputs and will start Unity to rebuild a missing or stale bundle.

## Storage, network and rendering

`./tests/verify.ps1` runs the Play Mode checks alone against the current shader bundle. Pass `-UnityExe` and `-Managed` to override the editor and game assembly locations.

The script stages the actual lighting, synchronization and rendering sources in `obj/LightChecks`. It copies Newtonsoft.Json from the installed game. Storage checks use disposable board IDs and a temporary cache directory. The script does not read a campaign or a player's saved lights. Expected write and parse warnings are part of the tests. A successful run writes `DL PASS` to `obj/LightChecks/check.log`.

The network tests exchange real protocol packets between sessions in memory. The game interfaces in `BoardDouble.cs` provide a small synthetic board and catalog. The Play Mode suite exercises the bundled shaders, graphics resources, command buffers and native lights. Its mock zone does not issue a live game culling dispatch. The allocation metric is conditional on a positive-control allocation being detected.

## Shader checks

`VerifyDynamicLights.Run` in `unity_shader_builder/Assets/Editor` exercises the actual compute dispatch with synthetic GPU buffers, cubemap faces, the PCSS penumbra, spotlights and miniature shadow masking. See `unity_shader_builder/verify-gpu.log`. Its benchmark covers the lighting pass alone.

## In-game checks

- Open the panel with Delete, create a spotlight, reset its controls, then try Esc during a drag and while editing text.
- Move a miniature past a torch and a small prop. Switch Native and PCSS, change shadow resolution and reload the board.
- With two clients, switch GM roles, try player preview and rejoin the board. Confirm only the active GM edits lights and both clients see the updated layout.
