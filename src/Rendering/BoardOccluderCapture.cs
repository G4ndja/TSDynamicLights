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
    // Read live board geometry with the same culling kernel as native view maps, keeping
    // pooled per-light GPU argument/transform layouts so round-robining multiple torches
    // at 30/60 Hz never thrashes CommandBuffers or CPU->GPU SetData uploads.
    internal sealed class BoardOccluderCapture : IDisposable
    {
        private const int MaxCachedPlans = 12;
        private const int PlanIdleFrames = 360;

        private sealed class LightPlan : IDisposable
        {
            public readonly CommandBuffer[] Faces = new CommandBuffer[6];
            public readonly MaterialPropertyBlock Properties = new MaterialPropertyBlock();
            public int[] LastCounts = Array.Empty<int>();
            public int[] Offsets;
            public IndirectInstancingArgs[] InitialArgs;
            public ComputeBuffer OffsetBuffer, Transforms;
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
                Args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.CopyDestination, capacity * 6, stride);
                OffsetBuffer = new ComputeBuffer(capacity, sizeof(int), ComputeBufferType.Structured);
                LayoutDirty = true;
            }

            public void EnsureTransforms(int required)
            {
                if (Transforms != null && required <= Transforms.count) return;
                ClearFaces();
                Transforms?.Release();
                Transforms = new ComputeBuffer(checked((required + 1023) / 1024 * 1024), 64, ComputeBufferType.Structured);
                LayoutDirty = true;
            }

            public bool CountsChanged(int[] counts, int meshCount)
            {
                for (int i = 0; i < meshCount; ++i)
                    if (counts[i] != LastCounts[i]) return true;
                return false;
            }

            public void Dispose()
            {
                for (int i = 0; i < Faces.Length; ++i) Faces[i].Release();
                Transforms?.Release();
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

        private readonly Dictionary<LightEntry, LightPlan> _plans = new Dictionary<LightEntry, LightPlan>();
        private readonly List<LightEntry> _evict = new List<LightEntry>();
        private readonly List<ZoneGpuState> _visible = new List<ZoneGpuState>();
        private readonly BList<ZonePresentation> _zones;
        private readonly ComputeShader _cull;
        private readonly int _kernel;
        private readonly CubemapFaceCommands _draw;
        private int[] _counts = Array.Empty<int>();

        public BoardOccluderCapture(BoardPresentation board, ComputeShader prototype)
        {
            var field = typeof(BoardPresentation).GetField("_zonePresentations", BindingFlags.Instance | BindingFlags.NonPublic);
            var zones = field?.GetValue(board);
            _zones = zones?.GetType().GetField("List")?.GetValue(zones) as BList<ZonePresentation>
                ?? throw new NotSupportedException("Board zone list unavailable.");
            _kernel = prototype.FindKernel("TS_Zone_CullToFace");
            _cull = Object.Instantiate(prototype);
            _draw = new CubemapFaceCommands();
        }

        public bool UsesCamera => _draw.UsesCamera;

        public void InvalidateZone(Bounds zoneBounds)
        {
            foreach (var plan in _plans.Values)
                if (plan.LastBounds.Intersects(zoneBounds))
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
        }

        public int RefreshMiniatures(Camera camera, LightEntry light, Vector3 eye, int faceMask,
            MiniatureCasters minis, Material material, Func<RenderTexture> ensureMiniatureTarget,
            Func<int, RenderTexture> getDepthForSize) =>
            _draw.RefreshMiniatures(camera, light, eye, faceMask, minis, material, ensureMiniatureTarget, getDepthForSize);

        public int Capture(BoardPresentation board, Camera camera, LightEntry light, Vector3 eye, int faceMask,
            RenderTexture target, RenderTexture sharedDepth, Material occluder, Mesh floor, Material floorMaterial,
            MiniatureCasters minis, Material miniatureMaterial, Func<RenderTexture> ensureMiniatureTarget,
            Func<int, RenderTexture> getDepthForSize)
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
                    _counts[batch.MeshRendererIndex.AsInt] += batch.InstanceCount;
                    total += batch.InstanceCount;
                }
                if (zone.ZoneGpuState.MostRecentTotalInstanceCount > 0)
                    _visible.Add(zone.ZoneGpuState);
            }
            if (total == 0)
            {
                return _draw.Render(camera, eye, range, target, sharedDepth, floor, floorMaterial, faceMask, null,
                    minis, light, miniatureMaterial, ensureMiniatureTarget, getDepthForSize);
            }

            var plan = GetOrCreatePlan(light);
            plan.LastBounds = bounds;
            plan.EnsureCatalog(meshCount);
            plan.EnsureTransforms(checked(6 * total));
            if (plan.LayoutDirty || plan.CountsChanged(_counts, meshCount))
                RecordLayout(plan, meshCount, total, occluder);

            Graphics.CopyBuffer(plan.Template, plan.Args);
            board.ShaderStateManager.GetGpuStateInternals(out var state);
            _cull.SetBuffer(_kernel, MasterTransforms, plan.Transforms);
            _cull.SetBuffer(_kernel, DrawArgs, plan.Args);
            _cull.SetBuffer(_kernel, OffsetsId, plan.OffsetBuffer);
            _cull.SetBuffer(_kernel, ShaderState, state);
            _cull.SetVector(EyePosition, new Vector4(eye.x, eye.y, eye.z, 1f));
            _cull.SetInt(FaceStride, total);
            foreach (var zone in _visible) zone.Cull(_kernel, _cull, null);
            return _draw.Render(camera, eye, range, target, sharedDepth, floor, floorMaterial, faceMask, plan.Faces,
                minis, light, miniatureMaterial, ensureMiniatureTarget, getDepthForSize);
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

        private void RecordLayout(LightPlan plan, int meshCount, int faceStride, Material material)
        {
            plan.ClearFaces();
            int offset = 0;
            for (int i = 0; i < meshCount; ++i)
            {
                plan.Offsets[i] = offset;
                if (_counts[i] == 0) continue;
                var renderer = PlaceableManager.GetAssetMeshRendererByGlobalIndex(i);
                var mesh = renderer.OccluderMesh != null ? renderer.OccluderMesh : renderer.Mesh;
                var args = new IndirectInstancingArgs(mesh, renderer.SubMeshIndex);
                for (int face = 0; face < 6; ++face)
                    plan.InitialArgs[6 * i + face] = args;
                CubemapFaceCommands.AddMesh(plan.Faces, plan.Properties, mesh, renderer.SubMeshIndex, material,
                    i, offset, faceStride, plan.Transforms, plan.Args);
                offset += _counts[i];
            }
            plan.Template.SetData(plan.InitialArgs);
            plan.OffsetBuffer.SetData(plan.Offsets);
            Array.Copy(_counts, plan.LastCounts, meshCount);
            plan.LayoutDirty = false;
        }

        public void Dispose()
        {
            _draw.Dispose();
            foreach (var plan in _plans.Values) plan.Dispose();
            _plans.Clear();
            Object.Destroy(_cull);
        }
    }
}
