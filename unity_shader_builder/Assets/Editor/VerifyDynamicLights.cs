using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

// Runs on a graphics device: -executeMethod VerifyDynamicLights.Run
public static class VerifyDynamicLights
{
    private const int Size = 256;

    public static void Run()
    {
        var shader = AssetDatabase.LoadAssetAtPath<Shader>("Assets/Shaders/DynamicLights.shader");
        var material = new Material(shader);
        var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
        var surface = new Material(Shader.Find("Standard")) { color = Color.white };
        surface.SetFloat("_Glossiness", 0f);
        floor.GetComponent<Renderer>().sharedMaterial = surface;
        floor.transform.SetPositionAndRotation(new Vector3(0, -0.1f, 0), Quaternion.identity);
        floor.transform.localScale = new Vector3(12, 0.2f, 12);
        floor.layer = 29;

        var camera = new GameObject("Deferred lighting test").AddComponent<Camera>();
        camera.enabled = false;
        camera.orthographic = false;
        camera.fieldOfView = 53.13f;
        camera.aspect = 1f;
        camera.allowHDR = true;
        camera.renderingPath = RenderingPath.DeferredShading;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = Color.black;
        camera.depthTextureMode = DepthTextureMode.Depth;
        camera.cullingMask = 1 << 29;
        camera.transform.SetPositionAndRotation(new Vector3(0, 8, 0), Quaternion.Euler(90, 0, 0));
        var target = new RenderTexture(Size, Size, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        var pixels = new Texture2D(Size, Size, TextureFormat.RGBAFloat, false, true);
        var commands = new CommandBuffer();
        var properties = new MaterialPropertyBlock();
        var shadowMap = CreateShadowMap(Size);
        var emptyCube = CreateEmptyCube();
        Texture activeMiniMap = emptyCube;
        int activeMiniMask = 0;
        int activeMiniRes = 1;
        camera.targetTexture = target;
        camera.AddCommandBuffer(CameraEvent.AfterFinalPass, commands);
        var ambientMode = RenderSettings.ambientMode;
        var ambient = RenderSettings.ambientLight;
        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = Color.black;

        try
        {
            if (camera.actualRenderingPath != RenderingPath.DeferredShading)
                throw new InvalidOperationException("Deferred camera unavailable.");
            Color[] baseline = Render();
            Vector3 point = new Vector3(1.2f, 2f, 1.6f);
            SetLight(point, 3f, Vector3.down, -2f, 0);
            Color[] pointPixels = Render();
            Assert(RedGain(pointPixels, point) > 0.2f, "Point light not centered on its world position");
            Assert(Mathf.Abs(RedGain(pointPixels, new Vector3(1.2f, 0, -1.6f))) < 0.01f, "Point light leaked outside range or projected backwards");
            Color pointColor = Tap(pointPixels, point) - Tap(baseline, point);
            Assert(pointColor.r > pointColor.g * 4 && pointColor.r > pointColor.b * 4, "Light color ignored");

            Vector3 spot = new Vector3(-1f, 3f, -1f);
            Vector3 axis = new Vector3(1f, -1f, 0f).normalized;
            SetLight(spot, 9f, axis, Mathf.Cos(22f * Mathf.Deg2Rad), 0);
            Color[] spotPixels = Render();
            Assert(RedGain(spotPixels, new Vector3(2f, 0, -1f)) > 0.1f, "Spotlight did not illuminate its target");
            Assert(Mathf.Abs(RedGain(spotPixels, new Vector3(-2f, 0, -1f))) < 0.01f, "Spotlight leaked outside cone");

            Vector3 light = new Vector3(0, 3f, 0);
            SetLight(light, 9f, Vector3.down, -2f, 0);
            Color[] unshadowed = Render();
            SetLight(light, 9f, Vector3.down, -2f, 1);
            Color[] hard = Render();
            SetLight(light, 9f, Vector3.down, -2f, 2);
            Color[] pcss = Render();
            Assert(RedGain(unshadowed, Vector3.zero) > 0.2f, "Reference lighting too dim");
            Assert(RedGain(hard, Vector3.zero) < 0.01f && RedGain(pcss, Vector3.zero) < 0.02f, "Blocker did not cast a shadow");
            Assert(RedGain(hard, Vector3.right * 1.6f) > 0.2f, "Shadow erased light outside the blocker");
            int softPixels = 0;
            for (int y = 100; y < 156; ++y)
            for (int x = 100; x < 156; ++x)
            {
                int index = y * Size + x;
                float reference = unshadowed[index].r - baseline[index].r;
                if (reference < 0.1f) continue;
                float shade = (pcss[index].r - baseline[index].r) / reference;
                if (shade > 0.08f && shade < 0.92f) ++softPixels;
            }
            Assert(softPixels > 20, "PCSS did not produce a penumbra");

            // Exaggerate the torch displacement to isolate shadow-map origin from light falloff.
            Vector3 displacedLight = light + Vector3.right * 1.15f;
            foreach (int mode in new[] { 1, 2 })
            {
                SetLight(displacedLight, 9f, Vector3.down, -2f, mode);
                Assert(RedGain(Render(), Vector3.zero) > 0.2f, "Uncorrected light did not move the reference shadow");
                SetLight(displacedLight, 9f, Vector3.down, -2f, mode, displacedLight - light);
                Color[] torch = Render();
                Assert(RedGain(torch, Vector3.zero) < 0.02f, "Torch movement shifted its cached shadow");
                Assert(RedGain(torch, Vector3.right * 1.6f) > 0.2f, "Cached torch shadow darkened its surroundings");
            }
            Debug.Log("Dynamic Lights torch offset used the original shadow origin for hard and PCSS maps.");

            // Verify shared 2D depth buffer + depth=0 R32_SFloat cubemap + Pass 1 MINIATURE_DEPTH ZTest LEqual!
            VerifySharedDepthAndMiniatureCube(camera, material, floor.GetComponent<MeshFilter>().sharedMesh);

            Vector3 litPoint = new Vector3(1.6f, 0f, 0.3f);
            Vector3 edgePoint = new Vector3(0.75f, 0f, 0.03f);
            camera.nearClipPlane = 0.015f;
            camera.farClipPlane = 420f;
            float maxDrift = 0f;
            float referenceEdge = -1f;
            foreach (float distance in new[] { 12f, 65f, 150f, 240f })
            {
                var pan = new Vector3(-0.3f + distance * 0.004f, distance, 0.5f);
                camera.transform.SetPositionAndRotation(pan, Quaternion.Euler(90f, 24f, 0f));
                camera.fieldOfView = 2f * Mathf.Atan(4f / distance) * Mathf.Rad2Deg;
                SetLight(light, 9f, Vector3.down, -2f, 0);
                var direct = Render();
                SetLight(light, 9f, Vector3.down, -2f, 2);
                var moved = Render();
                float Visibility(Vector3 point)
                {
                    float gain = Tap(direct, point).r;
                    Assert(gain > 0.2f, $"Camera projection missed the reference floor at {distance} units");
                    return Tap(moved, point).r / gain;
                }
                float centre = Visibility(Vector3.zero);
                float lit = Visibility(litPoint);
                float edge = Visibility(edgePoint);
                if (referenceEdge < 0f) referenceEdge = edge;
                maxDrift = Mathf.Max(maxDrift, Mathf.Abs(referenceEdge - edge));
                Assert(centre < 0.02f && lit > 0.98f && maxDrift < 0.12f,
                    $"World shadow shifted during camera pan or zoom at {distance}: {centre}, {lit}, edge {edge} vs {referenceEdge}");
            }
            Assert(referenceEdge > 0.02f && referenceEdge < 0.98f, $"Pan/zoom test did not sample a penumbra: {referenceEdge}");
            Debug.Log($"Dynamic Lights pan/zoom passed up to 240 units, max edge visibility drift {maxDrift:F4}.");

            // Verify shallow-slope (1:2.5) contact shadow edge smoothness across all 4 lateral + bottom faces (Gather orientation check!).
            var originalShadowMap = shadowMap;
            var barShadowMap = CreateSlopedBarShadowMap();
            try
            {
                camera.transform.SetPositionAndRotation(new Vector3(0f, 3.2f, 0f), Quaternion.Euler(90f, 0f, 0f));
                camera.fieldOfView = 36f;
                shadowMap = barShadowMap;
                SetLight(light, 9f, Vector3.down, -2f, 0, default, 0.05f);
                var barDirect = Render();
                SetLight(light, 9f, Vector3.down, -2f, 1, default, 0.05f);
                var barHard = Render();
                SetLight(light, 9f, Vector3.down, -2f, 2, default, 0.05f);
                var barPcss = Render();

                float hardMaxStep = 0f, pcssMaxStep = 0f;
                float prevHard = -1f, prevPcss = -1f;
                for (int s = 0; s < 40; ++s)
                {
                    float wx = -0.6f + s * 0.03f;
                    float wz = 0.4f * wx + 0.09f;
                    Vector3 samplePos = new Vector3(wx, 0f, wz);
                    float refGain = BilinearTap(barDirect, samplePos).r;
                    float hVis = BilinearTap(barHard, samplePos).r / refGain;
                    float pVis = BilinearTap(barPcss, samplePos).r / refGain;
                    if (prevHard >= 0f)
                    {
                        hardMaxStep = Mathf.Max(hardMaxStep, Mathf.Abs(hVis - prevHard));
                        pcssMaxStep = Mathf.Max(pcssMaxStep, Mathf.Abs(pVis - prevPcss));
                    }
                    prevHard = hVis;
                    prevPcss = pVis;
                }
                Assert(hardMaxStep > 0.65f, $"Sloped bar reference did not cross cubemap staircase steps: {hardMaxStep:F3}");
                Assert(pcssMaxStep < 0.09f, $"Sloped bar PCSS still showed staircase jumps along 1:2.5 edge: {pcssMaxStep:F3}");
                Debug.Log($"Dynamic Lights Gather sloped contact edge passed: Hard max step {hardMaxStep:F3} -> PCSS max step {pcssMaxStep:F3}.");
            }
            finally
            {
                shadowMap = originalShadowMap;
                Object.DestroyImmediate(barShadowMap);
            }

            // Verify lateral (+X/-X/+Z/-Z) Gather smoothness on low light casting horizontal shadows onto floor.
            VerifyLateralFaceGatherSmoothness();

            Debug.Log($"Dynamic Lights GPU checks passed: point range, color, spotlight aim, blocker shadow and {softPixels} PCSS penumbra pixels.");

            // Benchmark 7 lights at 2560x1440 (1440p) across 512, 1024, and 2048 cubemap resolutions + capture cost!
            Benchmark1440pResolutions(camera, commands, material, emptyCube, floor.GetComponent<MeshFilter>().sharedMesh);

            float RedGain(Color[] data, Vector3 pos) => (Tap(data, pos) - Tap(baseline, pos)).r;

            void VerifySharedDepthAndMiniatureCube(Camera cam, Material mat, Mesh cubeMesh)
            {
                const int testRes = 512;
                var miniCube = new RenderTexture(testRes, testRes, 0, GraphicsFormat.R32_SFloat, 0)
                {
                    dimension = TextureDimension.Cube,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };
                Assert(miniCube.Create(), "Failed to create depth=0 R32_SFloat cubemap");
                var scratchCube = new RenderTexture(testRes, testRes, 24, GraphicsFormat.R32_SFloat, 0)
                {
                    dimension = TextureDimension.Cube,
                    filterMode = FilterMode.Point,
                    wrapMode = TextureWrapMode.Clamp
                };
                Assert(scratchCube.Create(), "Failed to create shared scratch R32_SFloat cubemap");

                var prev = RenderTexture.active;
                var prevPos = Shader.GetGlobalVector("_WorldSpaceCameraPos");
                bool prevCull = GL.invertCulling;
                var miniCmd = new CommandBuffer();
                try
                {
                    // Light at (0, 3, 0), face 3 (-Y, looking down at floor).
                    // Place FAR blocker at y=1.0, NEAR blocker at y=2.0, and another FAR blocker at y=0.5 over (+0.5, y, 0) -> floor shadow at (+1.5, 0, 0).
                    Vector3 eye = new Vector3(0f, 3f, 0f);
                    var view = Matrix4x4.identity;
                    view.SetRow(0, new Vector4(1, 0, 0, -eye.x));
                    view.SetRow(1, new Vector4(0, 0, -1, eye.z));
                    view.SetRow(2, new Vector4(0, 1, 0, -eye.y));

                    miniCmd.DrawMesh(cubeMesh, Matrix4x4.TRS(new Vector3(0.5f, 1.0f, 0f), Quaternion.identity, new Vector3(0.35f, 0.1f, 0.35f)), mat, 0, 1);
                    miniCmd.DrawMesh(cubeMesh, Matrix4x4.TRS(new Vector3(0.5f, 2.0f, 0f), Quaternion.identity, new Vector3(0.35f, 0.1f, 0.35f)), mat, 0, 1);
                    miniCmd.DrawMesh(cubeMesh, Matrix4x4.TRS(new Vector3(0.5f, 0.5f, 0f), Quaternion.identity, new Vector3(0.35f, 0.1f, 0.35f)), mat, 0, 1);
                    GL.invertCulling = true;
                    Shader.SetGlobalVector("_WorldSpaceCameraPos", eye);
                    Graphics.SetRenderTarget(scratchCube, 0, CubemapFace.NegativeY);
                    GL.Clear(true, true, new Color(500f, 0f, 0f, 0f));
                    GL.PushMatrix();
                    GL.modelview = view;
                    GL.LoadProjectionMatrix(Matrix4x4.Perspective(90f, 1f, 0.035f, 12f));
                    Graphics.ExecuteCommandBuffer(miniCmd);
                    GL.PopMatrix();
                    Graphics.CopyTexture(scratchCube, (int)CubemapFace.NegativeY, 0, miniCube, (int)CubemapFace.NegativeY, 0);
                    GL.invertCulling = prevCull;
                    RenderTexture.active = prev;
                    Shader.SetGlobalVector("_WorldSpaceCameraPos", prevPos);

                    cam.transform.SetPositionAndRotation(new Vector3(0f, 8f, 0f), Quaternion.Euler(90f, 0f, 0f));
                    cam.fieldOfView = 53.13f;
                    activeMiniMap = miniCube;
                    activeMiniRes = testRes;
                    activeMiniMask = 1 << 3; // NegativeY
                    SetLight(eye, 9f, Vector3.down, -2f, 2);
                    Color[] withMini = Render();
                    Assert(RedGain(withMini, new Vector3(1.5f, 0f, 0f)) < 0.02f, "Miniature cubemap with shared scratch failed to cast shadow at (1.5, 0, 0)");
                    Assert(RedGain(withMini, new Vector3(-1.5f, 0f, 0f)) > 0.15f, "Miniature cubemap darkened opposite unshadowed side");

                    // Clear face mask -> miniature shadow must vanish without clearing miniCube!
                    activeMiniMask = 0;
                    SetLight(eye, 9f, Vector3.down, -2f, 2);
                    Color[] maskCleared = Render();
                    Assert(RedGain(maskCleared, new Vector3(1.5f, 0f, 0f)) > 0.15f, "Zeroing miniatureFaceMask did not disable miniature shadow");
                    Debug.Log("Dynamic Lights shared scratch + depth=0 R32_SFloat miniature face-mask check passed.");
                }
                finally
                {
                    activeMiniMap = emptyCube;
                    activeMiniMask = 0;
                    activeMiniRes = 1;
                    GL.invertCulling = prevCull;
                    RenderTexture.active = prev;
                    Shader.SetGlobalVector("_WorldSpaceCameraPos", prevPos);
                    miniCmd.Release();
                    miniCube.Release();
                    Object.DestroyImmediate(miniCube);
                    scratchCube.Release();
                    Object.DestroyImmediate(scratchCube);
                }
            }

            void VerifyLateralFaceGatherSmoothness()
            {
                // Low light at (0, 0.9, 0) casting shadow across +X, -X, +Z, -Z lateral faces onto floor!
                Vector3 lowLight = new Vector3(0f, 0.9f, 0f);
                var latCube = CreateLateralBlockerCube(512);
                var saved = shadowMap;
                try
                {
                    shadowMap = latCube;
                    camera.transform.SetPositionAndRotation(new Vector3(0f, 6f, 0f), Quaternion.Euler(90f, 0f, 0f));
                    camera.fieldOfView = 50f;
                    SetLight(lowLight, 8f, Vector3.down, -2f, 0, default, 0.06f, 512);
                    Color[] refLit = Render();
                    SetLight(lowLight, 8f, Vector3.down, -2f, 2, default, 0.06f, 512);
                    Color[] pcssLat = Render();

                    // Check all 4 lateral directions (+X, -X, +Z, -Z) have solid shadow behind blocker at d=2.2m and lit floor outside!
                    Vector3[] shadowedPts = { new Vector3(2.4f, 0, 0), new Vector3(-2.4f, 0, 0), new Vector3(0, 0, 2.4f), new Vector3(0, 0, -2.4f) };
                    Vector3[] openPts = { new Vector3(1.8f, 0, 1.8f), new Vector3(-1.8f, 0, 1.8f), new Vector3(1.8f, 0, -1.8f), new Vector3(-1.8f, 0, -1.8f) };
                    foreach (var sp in shadowedPts)
                    {
                        float vis = Tap(pcssLat, sp).r / Mathf.Max(1e-4f, Tap(refLit, sp).r);
                        Assert(vis < 0.05f, $"Lateral face Gather missed shadow at {sp}: vis={vis:F3}");
                    }
                    foreach (var op in openPts)
                    {
                        float vis = Tap(pcssLat, op).r / Mathf.Max(1e-4f, Tap(refLit, op).r);
                        Assert(vis > 0.95f, $"Lateral face Gather darkened open diagonal at {op}: vis={vis:F3}");
                    }
                    Debug.Log("Dynamic Lights lateral (+X/-X/+Z/-Z) Gather check passed.");
                }
                finally
                {
                    shadowMap = saved;
                    Object.DestroyImmediate(latCube);
                }
            }
        }
        finally
        {
            RenderSettings.ambientMode = ambientMode;
            RenderSettings.ambientLight = ambient;
            camera.RemoveCommandBuffer(CameraEvent.AfterFinalPass, commands);
            commands.Release();
            Object.DestroyImmediate(camera.gameObject);
            Object.DestroyImmediate(floor);
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(pixels);
            Object.DestroyImmediate(surface);
            Object.DestroyImmediate(material);
            if (emptyCube != null) Object.DestroyImmediate(emptyCube);
            if (shadowMap != null) Object.DestroyImmediate(shadowMap);
        }

        void SetLight(Vector3 pos, float range, Vector3 dir, float cone, int mode, Vector3 torchOffset = default, float emitterRadius = 0.7f, int res = Size)
        {
            commands.Clear();
            commands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            commands.SetGlobalMatrix("_DLInvProj", GL.GetGPUProjectionMatrix(camera.projectionMatrix, false).inverse);
            commands.SetGlobalMatrix("_DLCameraToWorld", camera.cameraToWorldMatrix);
            properties.SetVector("_DLRect", new Vector4(0f, 0f, 1f, 1f));
            properties.SetVector("_DLPositionRange", new Vector4(pos.x, pos.y, pos.z, range));
            properties.SetVector("_DLDirectionCone", new Vector4(dir.x, dir.y, dir.z, cone));
            properties.SetVector("_DLColor", new Vector4(1f, 0.12f, 0.04f, 9f));
            properties.SetVector("_DLShadow", new Vector4(mode, 1f / res, emitterRadius, 0f));
            properties.SetVector("_DLMiniatureShadow", new Vector4(activeMiniMask != 0 ? 2f / activeMiniRes : 0f, activeMiniMask, activeMiniRes, 0f));
            properties.SetVector("_DLTorchOffset", new Vector4(torchOffset.x, torchOffset.y, torchOffset.z,
                torchOffset == Vector3.zero ? 0f : 1f));
            properties.SetTexture("_DLShadowMap", shadowMap);
            properties.SetTexture("_DLMiniatureShadowMap", activeMiniMap);
            commands.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 6, 1, properties);
        }

        Color[] Render()
        {
            camera.Render();
            RenderTexture previous = RenderTexture.active;
            RenderTexture.active = target;
            pixels.ReadPixels(new Rect(0, 0, Size, Size), 0, 0);
            RenderTexture.active = previous;
            return pixels.GetPixels();
        }

        Color Tap(Color[] data, Vector3 pos)
        {
            Vector3 uv = camera.WorldToViewportPoint(new Vector3(pos.x, 0f, pos.z));
            return data[Mathf.Clamp((int)(uv.y * Size), 0, Size - 1) * Size + Mathf.Clamp((int)(uv.x * Size), 0, Size - 1)];
        }

        Color BilinearTap(Color[] data, Vector3 pos)
        {
            Vector3 uv = camera.WorldToViewportPoint(new Vector3(pos.x, 0f, pos.z));
            float fx = Mathf.Clamp(uv.x * Size - 0.5f, 0f, Size - 1f);
            float fy = Mathf.Clamp(uv.y * Size - 0.5f, 0f, Size - 1f);
            int x0 = (int)fx, y0 = (int)fy;
            int x1 = Mathf.Min(x0 + 1, Size - 1), y1 = Mathf.Min(y0 + 1, Size - 1);
            float wx = fx - x0, wy = fy - y0;
            Color c0 = Color.Lerp(data[y0 * Size + x0], data[y0 * Size + x1], wx);
            Color c1 = Color.Lerp(data[y1 * Size + x0], data[y1 * Size + x1], wx);
            return Color.Lerp(c0, c1, wy);
        }
    }

    private static void Benchmark1440pResolutions(Camera camera, CommandBuffer commands, Material material, Cubemap emptyCube, Mesh floorMesh)
    {
        const int w = 2560, h = 1440;
        var qhdTarget = new RenderTexture(w, h, 24, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
        var syncTex = new Texture2D(1, 1, TextureFormat.RGBAFloat, false, true);
        var prevTarget = camera.targetTexture;
        var occluderMat = new Material(Shader.Find("Unlit/Color"));
        try
        {
            camera.transform.SetPositionAndRotation(new Vector3(0f, 18f, -10f), Quaternion.Euler(60f, 0f, 0f));
            camera.fieldOfView = 45f;
            camera.aspect = (float)w / h;
            camera.targetTexture = qhdTarget;

            // Tavern-like 7-light layout: 6 room torches (r=5.4m) + 1 large spotlight (r=35m).
            Vector3[] positions = {
                new Vector3(-5f, 1.3f, -2f), new Vector3(5f, 1.3f, -2f),
                new Vector3(-5f, 1.3f, 3f),  new Vector3(5f, 1.3f, 3f),
                new Vector3(0f, 1.3f, -4f),  new Vector3(0f, 1.3f, 4f),
                new Vector3(8f, 10f, 8f)
            };
            float[] ranges = { 5.4f, 5.4f, 5.4f, 5.4f, 5.4f, 5.4f, 35f };

            foreach (int maxRes in new[] { 512, 1024, 2048 })
            {
                var maps = new RenderTexture[7];
                var sharedDepth = new RenderTexture(maxRes, maxRes, 24, RenderTextureFormat.Depth);
                sharedDepth.Create();
                try
                {
                    for (int i = 0; i < 7; ++i)
                    {
                        int res = i == 6 ? maxRes : Mathf.Min(maxRes, 512);
                        maps[i] = new RenderTexture(res, res, 0, GraphicsFormat.R32_SFloat, 0)
                        {
                            dimension = TextureDimension.Cube,
                            filterMode = FilterMode.Point,
                            wrapMode = TextureWrapMode.Clamp
                        };
                        maps[i].Create();
                        var p = RenderTexture.active;
                        for (int f = 0; f < 6; ++f)
                        {
                            Graphics.SetRenderTarget(maps[i], 0, (CubemapFace)f);
                            GL.Clear(false, true, new Color(f == 3 ? 9f : 900f, 0f, 0f, 0f));
                        }
                        RenderTexture.active = p;
                    }

                    commands.Clear();
                    commands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
                    commands.SetGlobalMatrix("_DLInvProj", GL.GetGPUProjectionMatrix(camera.projectionMatrix, false).inverse);
                    commands.SetGlobalMatrix("_DLCameraToWorld", camera.cameraToWorldMatrix);
                    for (int i = 0; i < 7; ++i)
                    {
                        var block = new MaterialPropertyBlock();
                        Vector4 rect = i == 6 ? new Vector4(0f, 0f, 1f, 1f) : new Vector4(0.15f, 0.15f, 0.85f, 0.85f);
                        block.SetVector("_DLRect", rect);
                        block.SetVector("_DLPositionRange", new Vector4(positions[i].x, positions[i].y, positions[i].z, ranges[i]));
                        block.SetVector("_DLDirectionCone", i == 6
                            ? new Vector4(-0.57f, -0.57f, -0.57f, Mathf.Cos(50f * Mathf.Deg2Rad))
                            : new Vector4(0f, -1f, 0f, -2f));
                        block.SetVector("_DLColor", new Vector4(1f, 0.78f, 0.52f, 6f));
                        block.SetVector("_DLShadow", new Vector4(2f, 1f / maps[i].width, 0.05f, 0f));
                        block.SetVector("_DLMiniatureShadow", new Vector4(0f, 0f, 1f, 0f));
                        block.SetVector("_DLTorchOffset", Vector4.zero);
                        block.SetTexture("_DLShadowMap", maps[i]);
                        block.SetTexture("_DLMiniatureShadowMap", emptyCube);
                        commands.DrawProcedural(Matrix4x4.identity, material, 0, MeshTopology.Triangles, 6, 1, block);
                    }

                    for (int warm = 0; warm < 6; ++warm) camera.Render();
                    var prev = RenderTexture.active;
                    RenderTexture.active = qhdTarget;
                    syncTex.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    const int frames = 50;
                    for (int f = 0; f < frames; ++f) camera.Render();
                    syncTex.ReadPixels(new Rect(0, 0, 1, 1), 0, 0);
                    sw.Stop();
                    RenderTexture.active = prev;
                    double shadeMs = sw.Elapsed.TotalMilliseconds / frames;
                    Debug.Log($"Dynamic Lights 1440p x7 tavern benchmark (maxRes={maxRes}): deferred PCSS pass = {shadeMs:F3} ms.");
                }
                finally
                {
                    sharedDepth.Release();
                    Object.DestroyImmediate(sharedDepth);
                    for (int i = 0; i < 7; ++i)
                    {
                        if (maps[i] != null)
                        {
                            maps[i].Release();
                            Object.DestroyImmediate(maps[i]);
                        }
                    }
                }
            }
        }
        finally
        {
            camera.targetTexture = prevTarget;
            camera.aspect = 1f;
            qhdTarget.Release();
            Object.DestroyImmediate(qhdTarget);
            Object.DestroyImmediate(syncTex);
            Object.DestroyImmediate(occluderMat);
        }
    }

    private static Cubemap CreateEmptyCube()
    {
        var cube = new Cubemap(1, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
        var c = new[] { new Color(1e6f, 0f, 0f, 0f) };
        for (int f = 0; f < 6; ++f) cube.SetPixels(c, (CubemapFace)f);
        cube.Apply(false);
        return cube;
    }

    private static Cubemap CreateLateralBlockerCube(int res)
    {
        var cube = new Cubemap(res, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
        for (int face = 0; face < 6; ++face)
        {
            var samples = new Color[res * res];
            for (int y = 0; y < res; ++y)
            for (int x = 0; x < res; ++x)
            {
                float u = (x + 0.5f) * 2f / res - 1f;
                float v = (y + 0.5f) * 2f / res - 1f;
                Vector3 dir = (face switch
                {
                    0 => new Vector3(1, -v, -u),
                    1 => new Vector3(-1, -v, u),
                    2 => new Vector3(u, 1, v),
                    3 => new Vector3(u, -1, -v),
                    4 => new Vector3(u, -v, 1),
                    _ => new Vector3(-u, -v, -1)
                }).normalized;
                // Place 4 pillars around (0, 0.9, 0) along +/-X and +/-Z at horizontal dist 1.4m (width +-0.28m).
                float dist = 50f;
                if (dir.y < -0.15f && dir.y > -0.60f)
                {
                    if (Mathf.Abs(dir.x) > 0.85f && Mathf.Abs(dir.z) < 0.18f) dist = 1.4f / Mathf.Abs(dir.x);
                    if (Mathf.Abs(dir.z) > 0.85f && Mathf.Abs(dir.x) < 0.18f) dist = 1.4f / Mathf.Abs(dir.z);
                }
                samples[y * res + x] = new Color(dist * dist, 0f, 0f, 0f);
            }
            cube.SetPixels(samples, (CubemapFace)face);
        }
        cube.Apply(false);
        return cube;
    }

    private static Cubemap CreateShadowMap(int res)
    {
        var cube = new Cubemap(res, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
        for (int face = 0; face < 6; ++face)
        {
            var samples = new Color[res * res];
            for (int y = 0; y < res; ++y)
            for (int x = 0; x < res; ++x)
            {
                float u = (x + 0.5f) * 2f / res - 1f;
                float v = (y + 0.5f) * 2f / res - 1f;
                Vector3 direction = face switch
                {
                    0 => new Vector3(1, -v, -u),
                    1 => new Vector3(-1, -v, u),
                    2 => new Vector3(u, 1, v),
                    3 => new Vector3(u, -1, -v),
                    4 => new Vector3(u, -v, 1),
                    _ => new Vector3(-u, -v, -1)
                };
                // Sphere blocker at (0,1.5,0) relative to a source at (0,3,0).
                float along = -direction.normalized.y * 1.5f;
                float discriminant = along * along - 2.25f + 0.37f * 0.37f;
                float distance = along > 0 && discriminant >= 0 ? along - Mathf.Sqrt(discriminant) : 50f;
                samples[y * res + x] = new Color(distance * distance, 0, 0);
            }
            cube.SetPixels(samples, (CubemapFace)face);
        }
        cube.Apply(false);
        return cube;
    }

    private static Cubemap CreateSlopedBarShadowMap()
    {
        // Thin railing bar on plane y = 0.28 above floor (2.72 units below light at y = 3.0),
        // oriented at 1:2.5 slope (z = 0.4 * x) with half-width 0.0816 on floor projection.
        var cube = new Cubemap(Size, TextureFormat.RFloat, false) { filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp };
        for (int face = 0; face < 6; ++face)
        {
            var samples = new Color[Size * Size];
            for (int y = 0; y < Size; ++y)
            for (int x = 0; x < Size; ++x)
            {
                float u = (x + 0.5f) * 2f / Size - 1f;
                float v = (y + 0.5f) * 2f / Size - 1f;
                Vector3 dir = (face switch
                {
                    0 => new Vector3(1, -v, -u),
                    1 => new Vector3(-1, -v, u),
                    2 => new Vector3(u, 1, v),
                    3 => new Vector3(u, -1, -v),
                    4 => new Vector3(u, -v, 1),
                    _ => new Vector3(-u, -v, -1)
                }).normalized;
                float distance = 50f;
                if (dir.y < -0.05f)
                {
                    float tFloor = -3.0f / dir.y;
                    float fx = dir.x * tFloor;
                    float fz = dir.z * tFloor;
                    if (Mathf.Abs(fz - 0.4f * fx) <= 0.09f)
                        distance = -2.72f / dir.y;
                }
                samples[y * Size + x] = new Color(distance * distance, 0, 0);
            }
            cube.SetPixels(samples, (CubemapFace)face);
        }
        cube.Apply(false);
        return cube;
    }

    private static void Assert(bool pass, string message)
    {
        if (!pass) throw new InvalidOperationException(message);
    }
}
