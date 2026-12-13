using System;
using System.Collections.Generic;
using System.Reflection;
using Bounce.ManagedCollections;
using Bouncyrock.Rendering;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace TSDynamicLights.Rendering
{
    // Culls live TaleSpire board geometry per cubemap face on GPU using exact AABB-vs-pyramid
    // and sphere-range intersection, matching native ShadowCastingMode & HideVolume rules.
    // Pooled per-light GPU argument/transform layouts avoid CommandBuffer/SetData thrashing.
    internal sealed class BoardOccluderCapture : IDisposable
    {
        public const int PassBoardDepth = 3;
        private const int MaxCachedPlans = 12;
        private const int PlanIdleFrames = 360;

        private sealed class LightPlan : IDisposable
        {
            public readonly CommandBuffer[] Faces = new CommandBuffer[6];
            public readonly MaterialPropertyBlock Properties = new MaterialPropertyBlock();
            public int[] LastCounts = Array.Empty<int>();
            public int[] Offsets;
            public IndirectInstancingArgs[] InitialArgs;
            public ComputeBuffer OffsetBuffer;
            public int RecordedMeshCount = -1;
            public GraphicsBuffer Template, Args;
            public Bounds LastBounds;
            public bool LayoutDirty = true;
            public int LastUsedFrame;

            public LightPlan()
            {
                for (int i = 0; i < Faces.Length; ++i)
                    Faces[i] = new CommandBuffer { name = "Dynamic lights face " + i };
            }

            public void ClearFaces()
            {
                for (int i = 0; i < Faces.Length; ++i)
                    Faces[i].Clear();
            }

            public void EnsureCatalog(int meshCount)
            {
                if (meshCount <= LastCounts.Length) return;
                ClearFaces();
                OffsetBuffer?.Release();
                Template?.Dispose();
                Args?.Dispose();
                int capacity = (meshCount + 63) / 64 * 64;
                LastCounts = new int[capacity];
                Offsets = new int[capacity];
                InitialArgs = new IndirectInstancingArgs[capacity * 6];
                int stride = GraphicsBuffer.IndirectDrawIndexedArgs.size;
                Template = new GraphicsBuffer(GraphicsBuffer.Target.CopySource, capacity * 6, stride);
                Args = new GraphicsBuffer(
                    GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.CopyDestination,
                    capacity * 6, stride);
                OffsetBuffer = new ComputeBuffer(capacity, sizeof(int), ComputeBufferType.Structured);
                LayoutDirty = true;
            }

            public bool CountsChanged(int[] counts, int meshCount)
            {
                if (RecordedMeshCount != meshCount) return true;
                for (int i = 0; i < meshCount; ++i)
                    if (counts[i] != LastCounts[i]) return true;
                return false;
            }

            public void Dispose()
            {
                for (int i = 0; i < Faces.Length; ++i) Faces[i].Release();
                OffsetBuffer?.Release();
                Template?.Dispose();
                Args?.Dispose();
            }
        }

        private static readonly int MasterTransforms = Shader.PropertyToID("TS_Zone_MasterTransformBuffer");
        private static readonly int DrawArgs = Shader.PropertyToID("TS_Zone_Draw_IndirectArgsBuffer");
        private static readonly int OffsetsId = Shader.PropertyToID("TS_Zone_AssetMeshRendererOffsetBuffer");
        private static readonly int ShaderState = Shader.PropertyToID("TS_Zone_ShaderStateBuffer");
        private static readonly int FaceStride = Shader.PropertyToID("TS_Zone_CubeCullSectionSize");
        private static readonly int EyePosition = Shader.PropertyToID("TS_Zone_CameraPosition");
        private static readonly int FaceMaskId = Shader.PropertyToID("_DLFaceMask");

        private readonly Dictionary<LightEntry, LightPlan> _plans = new Dictionary<LightEntry, LightPlan>();
        private readonly List<LightEntry> _evict = new List<LightEntry>();
        private readonly List<ZoneGpuState> _visible = new List<ZoneGpuState>();
        private readonly BList<ZonePresentation> _zones;
        private readonly ComputeShader _cull;
        private readonly int _kernel;
        private readonly bool _customCull;
        private readonly CubemapFaceCommands _draw;
        private ComputeBuffer _transforms;
        private int[] _counts = Array.Empty<int>();

        public BoardOccluderCapture(BoardPresentation board, ComputeShader customCull, ComputeShader fallbackPrototype)
        {
            var field = typeof(BoardPresentation).GetField("_zonePresentations", BindingFlags.Instance | BindingFlags.NonPublic);
            var zones = field?.GetValue(board);
            _zones = zones?.GetType().GetField("List")?.GetValue(zones) as BList<ZonePresentation>
                ?? throw new NotSupportedException("Board zone list unavailable.");

            if (customCull != null && customCull.HasKernel("CullToCubeFaces"))
            {
                _customCull = true;
                _kernel = customCull.FindKernel("CullToCubeFaces");
                _cull = Object.Instantiate(customCull);
            }
            else if (fallbackPrototype != null)
            {
                _customCull = false;
                _kernel = fallbackPrototype.FindKernel("TS_Zone_CullToFace");
                _cull = Object.Instantiate(fallbackPrototype);
            }
            else
            {
                throw new NotSupportedException("Board culling compute shader unavailable.");
            }
            _draw = new CubemapFaceCommands();
        }

        public bool UsesCamera => _draw.UsesCamera;
        public bool UsesCustomCull => _customCull;

        public void InvalidateZone(Bounds zoneBounds)
        {
            foreach (var plan in _plans.Values)
                if (plan.LastBounds.Intersects(zoneBounds))
                    plan.LayoutDirty = true;
        }

        public void InvalidateAll()
        {
            foreach (var plan in _plans.Values)
                plan.LayoutDirty = true;
        }

        public void Release(LightEntry light)
        {
            if (light == null) return;
            if (_plans.TryGetValue(light, out var plan))
            {
                plan.Dispose();
                _plans.Remove(light);
            }
        }

        public void Clear()
        {
            foreach (var plan in _plans.Values) plan.Dispose();
            _plans.Clear();
            _visible.Clear();
            _evict.Clear();
            _transforms?.Release();
            _transforms = null;
        }

        public int RefreshMiniatures(Camera camera, LightEntry light, Vector3 eye, int faceMask,
            MiniatureCasters minis, Material material, Func<RenderTexture> ensureMiniatureTarget,
            Func<int, RenderTexture> getDepthForSize) =>
            _draw.RefreshMiniatures(camera, light, eye, faceMask, minis, material, ensureMiniatureTarget, getDepthForSize);

        public int Capture(BoardPresentation board, Camera camera, LightEntry light, Vector3 eye, int faceMask,
            RenderTexture target, RenderTexture sharedDepth, Material occluder, int occluderPass, Mesh floor,
            Material floorMaterial, int floorPass, MiniatureCasters minis, Material miniatureMaterial,
            Func<RenderTexture> ensureMiniatureTarget, Func<int, RenderTexture> getDepthForSize)
        {
            PrunePlans();
            if (faceMask == 0) return 0;
            float range = light.Range;
            int meshCount = PlaceableManager.AssetMeshRendererCount;
            if (meshCount > _counts.Length) _counts = new int[(meshCount + 63) / 64 * 64];
            Array.Clear(_counts, 0, meshCount);
            _visible.Clear();
            var bounds = LightVolume.Bounds(light, light.Position);
            float pad = light.IsTorch ? 2f * TorchFlicker.MotionRadius : 0f;
            if (pad > 0f) bounds.Expand(2f * pad);
            float cullRadius = range + pad;
            float cullRadiusSq = cullRadius * cullRadius;
            var zones = _zones.GetBufferUnsafe(out int length);
            int total = 0;
            for (int z = 0; z < length; ++z)
            {
                var zone = zones[z];
                Bounds zoneBounds = zone.ZoneBoundsWithOverlap;
                if (!bounds.Intersects(zoneBounds) || zoneBounds.SqrDistance(light.Position) > cullRadiusSq) continue;
                var batches = zone.TsBatches;
                for (int b = 0; b < batches.Length; ++b)
                {
                    var batch = batches[b];
                    int index = batch.MeshRendererIndex.AsInt;
                    if ((uint)index >= (uint)meshCount)
                        throw new InvalidOperationException("Board mesh catalog is still loading.");
                    _counts[index] += batch.InstanceCount;
                    total += batch.InstanceCount;
                }
                if (zone.ZoneGpuState.MostRecentTotalInstanceCount > 0)
                    _visible.Add(zone.ZoneGpuState);
            }
            if (total == 0)
            {
                return _draw.Render(camera, eye, range, target, sharedDepth, floor, floorMaterial, floorPass, faceMask, null,
                    minis, light, miniatureMaterial, ensureMiniatureTarget, getDepthForSize);
            }

            var plan = GetOrCreatePlan(light);
            plan.LastBounds = bounds;
            plan.EnsureCatalog(meshCount);
            // Custom cull stores 1 matrix per instance (6 * total); TaleSpire's fallback TS_Zone_CullToFace
            // stores forward + inverse matrices per instance (2 * 6 * total).
            int matricesPerInstance = _customCull ? 1 : 2;
            EnsureTransforms(checked(matricesPerInstance * 6 * total));
            if (plan.LayoutDirty || plan.CountsChanged(_counts, meshCount))
                RecordLayout(plan, meshCount, total, occluder, occluderPass);

            Graphics.CopyBuffer(plan.Template, plan.Args);
            board.ShaderStateManager.GetGpuStateInternals(out var state);
            _cull.SetBuffer(_kernel, MasterTransforms, _transforms);
            _cull.SetBuffer(_kernel, DrawArgs, plan.Args);
            _cull.SetBuffer(_kernel, OffsetsId, plan.OffsetBuffer);
            _cull.SetBuffer(_kernel, ShaderState, state);
            _cull.SetVector(EyePosition, new Vector4(eye.x, eye.y, eye.z, _customCull ? cullRadius + 0.05f : 1f));
            _cull.SetInt(FaceStride, total);
            if (_customCull) _cull.SetInt(FaceMaskId, faceMask);
            foreach (var zone in _visible) zone.Cull(_kernel, _cull, null);
            return _draw.Render(camera, eye, range, target, sharedDepth, floor, floorMaterial, floorPass, faceMask, plan.Faces,
                minis, light, miniatureMaterial, ensureMiniatureTarget, getDepthForSize);
        }

        // Cull and draw are submitted sequentially for each light. Only the command
        // recording is persistent, so all plans can share the largest transform buffer.
        private void EnsureTransforms(int required)
        {
            if (_transforms != null && required <= _transforms.count) return;
            var replacement = new ComputeBuffer(checked((required + 1023) / 1024 * 1024), 64,
                ComputeBufferType.Structured);
            foreach (var plan in _plans.Values)
            {
                plan.ClearFaces();
                plan.Properties.Clear();
                plan.LayoutDirty = true;
            }
            _transforms?.Release();
            _transforms = replacement;
        }

        private LightPlan GetOrCreatePlan(LightEntry light)
        {
            int frame = Time.frameCount;
            if (_plans.TryGetValue(light, out var plan))
            {
                plan.LastUsedFrame = frame;
                return plan;
            }
            if (_plans.Count >= MaxCachedPlans)
            {
                LightEntry oldestKey = null;
                int oldestFrame = int.MaxValue;
                foreach (var kv in _plans)
                {
                    if (kv.Value.LastUsedFrame < oldestFrame)
                    {
                        oldestFrame = kv.Value.LastUsedFrame;
                        oldestKey = kv.Key;
                    }
                }
                if (oldestKey != null)
                {
                    _plans[oldestKey].Dispose();
                    _plans.Remove(oldestKey);
                }
            }
            plan = new LightPlan { LastUsedFrame = frame };
            _plans[light] = plan;
            return plan;
        }

        private void PrunePlans()
        {
            if (_plans.Count == 0) return;
            int frame = Time.frameCount;
            _evict.Clear();
            foreach (var kv in _plans)
                if (frame - kv.Value.LastUsedFrame > PlanIdleFrames)
                    _evict.Add(kv.Key);
            for (int i = 0; i < _evict.Count; ++i)
            {
                _plans[_evict[i]].Dispose();
                _plans.Remove(_evict[i]);
            }
        }

        private void RecordLayout(LightPlan plan, int meshCount, int faceStride, Material material, int shaderPass)
        {
            plan.ClearFaces();
            int offset = 0;
            for (int i = 0; i < meshCount; ++i)
            {
                // The compute shader can reserve a slot even if this renderer is
                // skipped below (missing mesh or shadow casting disabled).
                int start = offset;
                plan.Offsets[i] = start;
                offset += _counts[i];
                if (_counts[i] == 0) continue;
                var renderer = PlaceableManager.GetAssetMeshRendererByGlobalIndex(i);
                // Match Native SharedBatchRenderer: skip non-shadow-casting subassets when custom compute filters OptionsMask.
                if (_customCull && renderer.CastShadows == ShadowCastingMode.Off) continue;
                var mesh = renderer.OccluderMesh != null ? renderer.OccluderMesh : renderer.Mesh;
                if (mesh == null || mesh.subMeshCount <= 0) continue;
                int submesh = renderer.SubMeshIndex;
                if ((uint)submesh >= (uint)mesh.subMeshCount)
                {
                    if (mesh.subMeshCount != 1) continue;
                    submesh = 0;
                }
                var args = new IndirectInstancingArgs(mesh, submesh);
                for (int face = 0; face < 6; ++face)
                    plan.InitialArgs[6 * i + face] = args;
                CubemapFaceCommands.AddMesh(plan.Faces, plan.Properties, mesh, submesh, material,
                    shaderPass, i, start, faceStride, _transforms, plan.Args);
            }
            plan.Template.SetData(plan.InitialArgs);
            plan.OffsetBuffer.SetData(plan.Offsets);
            Array.Copy(_counts, plan.LastCounts, meshCount);
            plan.RecordedMeshCount = meshCount;
            plan.LayoutDirty = false;
        }

        public void Dispose()
        {
            _draw.Dispose();
            Clear();
            Object.Destroy(_cull);
        }
    }
}
