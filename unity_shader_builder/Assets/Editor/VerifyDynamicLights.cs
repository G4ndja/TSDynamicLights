using System;
using UnityEditor;
using UnityEngine;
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
        var shadowMap = CreateShadowMap();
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

            Debug.Log($"Dynamic Lights GPU checks passed: point range, color, spotlight aim, blocker shadow and {softPixels} PCSS penumbra pixels.");

            float RedGain(Color[] data, Vector3 pos) => (Tap(data, pos) - Tap(baseline, pos)).r;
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
            Object.DestroyImmediate(shadowMap);
        }

        void SetLight(Vector3 pos, float range, Vector3 dir, float cone, int mode, Vector3 torchOffset = default)
        {
            commands.Clear();
            commands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            commands.SetGlobalMatrix("_DLInvProj", GL.GetGPUProjectionMatrix(camera.projectionMatrix, false).inverse);
            commands.SetGlobalMatrix("_DLCameraToWorld", camera.cameraToWorldMatrix);
            properties.SetVector("_DLRect", new Vector4(0f, 0f, 1f, 1f));
            properties.SetVector("_DLPositionRange", new Vector4(pos.x, pos.y, pos.z, range));
            properties.SetVector("_DLDirectionCone", new Vector4(dir.x, dir.y, dir.z, cone));
            properties.SetVector("_DLColor", new Vector4(1f, 0.12f, 0.04f, 9f));
            properties.SetVector("_DLShadow", new Vector4(mode, 1f / Size, 0.7f, 0f));
            properties.SetVector("_DLTorchOffset", new Vector4(torchOffset.x, torchOffset.y, torchOffset.z,
                torchOffset == Vector3.zero ? 0f : 1f));
            properties.SetTexture("_DLShadowMap", shadowMap);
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
    }

    private static Cubemap CreateShadowMap()
    {
        var cube = new Cubemap(Size, TextureFormat.RFloat, false) { filterMode = FilterMode.Point };
        for (int face = 0; face < 6; ++face)
        {
            var samples = new Color[Size * Size];
            for (int y = 0; y < Size; ++y)
            for (int x = 0; x < Size; ++x)
            {
                float u = (x + 0.5f) * 2f / Size - 1f;
                float v = (y + 0.5f) * 2f / Size - 1f;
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
