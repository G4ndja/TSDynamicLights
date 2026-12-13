using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

// Minimal game-shaped interfaces for running the real capture code on a synthetic board.
// The compute kernel itself is tested with populated buffers by VerifyDynamicLights.Run.
namespace Bounce.ManagedCollections
{
    internal sealed class BList<T>
    {
        public T[] Values;
        public T[] GetBufferUnsafe(out int length) { length = Values.Length; return Values; }
    }
}

namespace Bouncyrock.Rendering
{
    internal struct IndirectInstancingArgs
    {
        public uint Count, Instances, Start, Vertex, First;
        public IndirectInstancingArgs(Mesh mesh, int submesh)
        {
            Count = mesh.GetIndexCount(submesh);
            Instances = Start = Vertex = First = 0;
        }
    }

    internal sealed class ZoneGpuState
    {
        public int MostRecentTotalInstanceCount => 0;
        public void Cull(int kernel, ComputeShader shader, object view) { }
    }
}

internal sealed class BoardPresentation : IDisposable
{
    private sealed class Zones
    {
        public Bounce.ManagedCollections.BList<ZonePresentation> List =
            new Bounce.ManagedCollections.BList<ZonePresentation> { Values = new[] { new ZonePresentation() } };
    }
    private readonly Zones _zonePresentations = new Zones();
    public ZonePresentation Zone => _zonePresentations.List.Values[0];
    public event Action<ZonePresentation> OnZoneHasPresented;
    public void Invalidate() => OnZoneHasPresented?.Invoke(Zone);
    public BoardPresentation ShaderStateManager => this;
    private readonly ComputeBuffer _dummy = new ComputeBuffer(1, 16);
    public void GetGpuStateInternals(out ComputeBuffer state) => state = _dummy;
    public void Dispose() => _dummy.Release();
}

internal sealed class ZonePresentation
{
    public Bounds ZoneBoundsWithOverlap => new Bounds(Vector3.zero, Vector3.one * 50);
    public readonly Bouncyrock.Rendering.ZoneGpuState ZoneGpuState = new Bouncyrock.Rendering.ZoneGpuState();
    public Batch[] TsBatches = Array.Empty<Batch>();
    internal struct Batch
    {
        public int Index, InstanceCount;
        public Batch MeshRendererIndex => this;
        public int AsInt => Index;
    }
}

internal class PlaceableManager
{
    public static PlaceableManager[] Catalog = Array.Empty<PlaceableManager>();
    public static int AssetMeshRendererCount => Catalog.Length;
    public static PlaceableManager GetAssetMeshRendererByGlobalIndex(int index) => Catalog[index];
    public Mesh Mesh;
    public Mesh OccluderMesh => null;
    public ShadowCastingMode CastShadows = ShadowCastingMode.On;
    public int SubMeshIndex => 0;
}

internal static class SharedBatchRenderer
{
    public static void SetBatchShadowRenderingState(bool enabled) { }
}
internal class CameraController
{
    public static bool HasInstance => false;
    public static CameraController Instance => null;
    public ComputeShader CullingComputeShader => null;
}
internal class ViewPointManager
{
    public static bool HasInstance => false;
    public static ViewPointManager Instance => null;
    public Shader TilePropOccluderShader => null;
    public Shader StandardOccluderShader => null;
}
internal class BoardSessionManager
{
    public static bool HasInstance => false;
    public static BoardSessionManager Board => null;
    public int SyncworthyGameEventsCounter => 0;
}
internal interface IGmOverlayRendererVisitor { void Visit(Renderer renderer); }
internal sealed class CreatureMorph { public bool HasLoaded => true; }
internal sealed class CreatureBoardAsset
{
    public Renderer Renderer;
    public Transform transform => Renderer.transform;
    public float Scale => 1;
    public bool IsVisible => true;
    public bool IsExplicitlyHidden => false;
    private readonly CreatureMorph _morph = new CreatureMorph();
    public bool TryGetActiveMorph(out CreatureMorph morph) { morph = _morph; return true; }
    public void VisitActiveHighlightableRenderers(IGmOverlayRendererVisitor visitor) => visitor.Visit(Renderer);
}
internal static class CreaturePresenter
{
    public static bool HasInstance => true;
    public static readonly List<CreatureBoardAsset> Assets = new List<CreatureBoardAsset>();
    public static List<CreatureBoardAsset> GetTempReadOnlyViewOfAllCreatureAssets() => Assets;
}
