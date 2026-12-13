using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using TSDynamicLights;
using TSDynamicLights.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

public static partial class LightChecks
{
    private static T Field<T>(object instance, string name) =>
        (T)instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic |
            BindingFlags.Public).GetValue(instance);

    private static void Rendering()
    {
        var bundle = AssetBundle.LoadFromFile(Path.GetFullPath("check.bundle"));
        var shader = bundle.LoadAsset<Shader>("Assets/Shaders/DynamicLights.shader");
        var cull = bundle.LoadAsset<ComputeShader>("Assets/Shaders/DynamicLightsCull.compute");
        Check(shader != null && shader.isSupported && cull.HasKernel("CullToCubeFaces"), "load bundled shaders");
        using var board = new BoardPresentation();
        using var cache = new ShadowCache(256, shader, cull, Log);
        cache.UseBoard(board);
        var cam = new GameObject().AddComponent<Camera>();
        cam.enabled = false;
        cam.renderingPath = RenderingPath.DeferredShading;
        cam.transform.position = new Vector3(0, 2, -6);
        var material = new Material(shader);
        var proj = Matrix4x4.Perspective(60f, 1f, 0.1f, 100f);
        proj.m02 = 0.3f;
        var bounds = new Bounds(new Vector3(0, 0, -10), Vector3.one);
        Check(LightVolume.TryViewportBounds(Matrix4x4.identity, proj, proj, 0.1f, false, bounds, true,
            out Vector4 projected) && projected.x < 0.35f && projected.z > 0.35f, "off-axis point projection");
        var mini = GameObject.CreatePrimitive(PrimitiveType.Cube);
        mini.transform.position = new Vector3(1, 1, 0);
        CreaturePresenter.Assets.Add(new CreatureBoardAsset { Renderer = mini.GetComponent<Renderer>() });
        PlaceableManager.Catalog = new[] {
            new PlaceableManager { CastShadows = ShadowCastingMode.Off },
            new PlaceableManager { Mesh = mini.GetComponent<MeshFilter>().sharedMesh }
        };
        board.Zone.TsBatches = new[] {
            new ZonePresentation.Batch { Index = 0, InstanceCount = 4 },
            new ZonePresentation.Batch { Index = 1, InstanceCount = 2 }
        };
        var light = new LightEntry();
        light.Normalize();
        var candidates = new List<ShadowCandidate> { new ShadowCandidate(light, new Vector4(0,0,1,1)) };
        void Tick() => cache.Update(cam, null, candidates, material);
        Tick();
        var map = cache.Map(light, out _, out var miniMap, out int mask);
        Check(map != null && map.IsCreated(), "board cubemap");
        Check(miniMap != null && mask != 0, "miniature depth populated");
        var plans = Field<IDictionary>(Field<object>(cache, "_capture"), "_plans");
        Check(Field<int[]>(plans[light], "Offsets")[1] == 4, "reserve skipped renderer's range");
        var depths = Field<IDictionary>(cache, "_sharedDepths");
        var scratch = (RenderTexture)depths[256];
        Check(scratch.dimension == TextureDimension.Tex2D, "reuse a single scratch face");
        for (int i = 0; i < 20; ++i) Tick();
        long control = GC.GetAllocatedBytesForCurrentThread();
        var allocation = new byte[8192];
        bool counterWorks = GC.GetAllocatedBytesForCurrentThread() - control >= allocation.Length;
        GC.KeepAlive(allocation);
        long baseline = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i) Tick();
        long allocated = GC.GetAllocatedBytesForCurrentThread() - baseline;
        Debug.Log(counterWorks ? $"DL stationary managed bytes x1000 = {allocated}"
            : "DL managed allocation metric skipped because the runtime counter is inactive");
        Check(cache.Map(light, out _, out _, out _) == map && depths[256] == scratch,
            "reuse main and scratch textures across 1000 updates");
        if (counterWorks) Check(allocated == 0, "no managed allocations on stationary synthetic board");
        miniMap.Release();
        Tick();
        var slot = Field<IDictionary>(cache, "_slots")[light];
        Check(Field<int>(slot, "DirtyMiniatureFaces") != 0, "lost miniature map queued");
        board.Invalidate();
        Tick();
        cache.Map(light, out _, out miniMap, out mask);
        Check(miniMap != null && miniMap.IsCreated() && mask != 0, "restore mini map");
        map.Release();
        Tick();
        Check(cache.Map(light, out _, out _, out _)?.IsCreated() == true, "restore board map");
        var second = light.Clone();
        second.Id = "second";
        candidates.Add(new ShadowCandidate(second, new Vector4(0,0,1,1)));
        Tick();
        Check(plans.Count == 2 && cache.Map(second, out _, out _, out _) != null, "two independent maps");
        board.Zone.TsBatches[1].InstanceCount = 256;
        board.Invalidate();
        Tick();
        Tick();
        Check(!Field<bool>(plans[light], "LayoutDirty") && !Field<bool>(plans[second], "LayoutDirty"),
            "rebind both plans on shared buffer growth");
        second.Enabled = false;
        candidates.RemoveAt(1);
        mini.transform.position = Vector3.one * 500;
        Tick();
        Check(Field<IDictionary>(cache.Miniatures, "_casters").Count == 0, "release distant caster");
        using var renderer = new LightRenderer(shader, () => 64, () => 120);
        renderer.Render(cam, new List<LightEntry>{ light }, cache);
        Check(cam.GetCommandBuffers(CameraEvent.AfterFinalPass).Length == 1, "custom attached");
        renderer.Render(null, null, cache);
        Check(cam.GetCommandBuffers(CameraEvent.AfterFinalPass).Length == 0, "custom detached");
        light.Enabled = false;
        candidates.Clear();
        Tick();
        Check(depths.Count == 0 && plans.Count == 0, "release idle buffers");
        light.Enabled = true;
        light.Torch = true;
        TorchFlicker.Sample(light, 7f, Color.white, true, out Vector3 offset, out _, out _);
        Check(light.Motion.GetOffset(light.Id, 7f) == offset && offset.magnitude <= TorchFlicker.MotionRadius,
            "shadow and flame share the same bounded offset");
        Check(light.Motion.GetOffset(light.Id, 9f) != offset, "torch animation advances");
        var native = new NativeLightRenderer(() => 64, () => 120);
        QualitySettings.shadows = ShadowQuality.All;
        QualitySettings.shadowDistance = 0;
        var lights = new List<LightEntry> { light };
        native.Render(cam, lights);
        Check(native.Visible == 1 && native.Shadowed == 0, "native lighting with shadows disabled");
        QualitySettings.shadowDistance = 50;
        native.Render(cam, lights);
        Check(native.Shadowed == 1, "native shadows recover");
        native.Clear();
        Check(native.Visible == 0 && native.Shadowed == 0, "clear native");
        CreaturePresenter.Assets.Clear();
        Object.Destroy(mini);
        Object.Destroy(material);
        Object.Destroy(cam.gameObject);
        TestScale();
    }

    private static void TestScale()
    {
        var host = new GameObject("Scaled miniature");
        var skin = host.AddComponent<SkinnedMeshRenderer>();
        var mesh = new Mesh();
        mesh.vertices = new[] { Vector3.right, Vector3.up, Vector3.forward };
        mesh.triangles = new[] { 0, 1, 2 };
        var weight = new BoneWeight { boneIndex0 = 0, weight0 = 1 };
        mesh.boneWeights = new[] { weight, weight, weight };
        mesh.bindposes = new[] { Matrix4x4.identity };
        skin.bones = new[] { host.transform };
        skin.rootBone = host.transform;
        skin.sharedMesh = mesh;
        host.transform.localScale = Vector3.one * 2;
        var baked = new Mesh();
        skin.BakeMesh(baked, true);
        Check(skin.localToWorldMatrix.MultiplyPoint3x4(baked.vertices[0]) == Vector3.right * 2,
            "miniature scale is applied once");
        Object.Destroy(baked);
        Object.Destroy(mesh);
        Object.Destroy(host);
    }
}
