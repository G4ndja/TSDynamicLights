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
    // Read live board geometry with the same culling kernel as native view maps, but keep
    // the capture's counters, offsets, transform buffer and draw commands separate from board rendering.
    internal sealed class BoardOccluderCapture : IDisposable
    {
        private static readonly int MasterTransforms = Shader.PropertyToID("TS_Zone_MasterTransformBuffer");
        private static readonly int DrawArgs = Shader.PropertyToID("TS_Zone_Draw_IndirectArgsBuffer");
        private static readonly int Offsets = Shader.PropertyToID("TS_Zone_AssetMeshRendererOffsetBuffer");
        private static readonly int ShaderState = Shader.PropertyToID("TS_Zone_ShaderStateBuffer");
        private static readonly int FaceStride = Shader.PropertyToID("TS_Zone_CubeCullSectionSize");
        private static readonly int EyePosition = Shader.PropertyToID("TS_Zone_CameraPosition");
        private readonly List<ZoneGpuState> _visible = new List<ZoneGpuState>();
        private readonly BList<ZonePresentation> _zones;
        private readonly ComputeShader _cull;
        private readonly int _kernel;
        private readonly CubemapFaceCommands _draw;
        private int[] _counts = Array.Empty<int>();
        private int[] _lastCounts = Array.Empty<int>();
        private int[] _offsets;
        private IndirectInstancingArgs[] _initialArgs;
        private ComputeBuffer _offsetBuffer, _transforms;
        private GraphicsBuffer _template, _args;
        private bool _layoutDirty = true;

        public BoardOccluderCapture(BoardPresentation board, ComputeShader prototype)
        {
            // TaleSpire exposes lookup by zone coordinate, but large placeables can extend outside
            // their owning zone. Read the live list once and use the native overlap bounds every capture.
            var field = typeof(BoardPresentation).GetField("_zonePresentations", BindingFlags.Instance | BindingFlags.NonPublic);
            var zones = field?.GetValue(board);
            _zones = zones?.GetType().GetField("List")?.GetValue(zones) as BList<ZonePresentation>
                ?? throw new NotSupportedException("Board zone list unavailable.");
            _kernel = prototype.FindKernel("TS_Zone_CullToFace");
            _cull = Object.Instantiate(prototype);
            _draw = new CubemapFaceCommands();
        }

        public bool UsesCamera => _draw.UsesCamera;

        public void RefreshMiniatures(Camera camera, RenderTexture target, LightEntry light,
            MiniatureCasters minis, Material material) => _draw.RefreshMiniatures(camera, target, light, minis, material);

        public void Capture(BoardPresentation board, Camera camera, LightEntry light,
            RenderTexture target, Material occluder, Mesh floor, Material floorMaterial,
            MiniatureCasters minis, Material miniatureMaterial)
        {
            Vector3 eye = light.Position;
            float range = light.Range;
            int faces = LightVolume.ShadowFaces(light);
            int meshCount = PlaceableManager.AssetMeshRendererCount;
            if (meshCount > _counts.Length) ResizeCatalog(meshCount);
            Array.Clear(_counts, 0, meshCount);
            _visible.Clear();
            var bounds = LightVolume.Bounds(light);
            var zones = _zones.GetBufferUnsafe(out int length);
            int total = 0;
            for (int z = 0; z < length; ++z)
            {
                var zone = zones[z];
                Bounds zoneBounds = zone.ZoneBoundsWithOverlap;
                if (!bounds.Intersects(zoneBounds) || zoneBounds.SqrDistance(eye) > range * range) continue;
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
                _draw.Render(camera, eye, range, target, floor, floorMaterial, faces, false, minis, light, miniatureMaterial);
                return;
            }

            // Match the native kernel's capacity for two matrices per face instance.
            int required = checked(2 * 6 * total);
            if (_transforms == null || required > _transforms.count)
            {
                _draw.Clear();
                _transforms?.Release();
                _transforms = new ComputeBuffer(checked((required + 1023) / 1024 * 1024), 64, ComputeBufferType.Structured);
                _cull.SetBuffer(_kernel, MasterTransforms, _transforms);
                _layoutDirty = true;
            }
            if (_layoutDirty || CountsChanged(meshCount))
                RecordLayout(meshCount, total, occluder);

            // Reset only our arguments. Layout changes upload the immutable template once;
            // moving the eye then requires a GPU copy and fresh visibility, with no GPU readback.
            Graphics.CopyBuffer(_template, _args);
            board.ShaderStateManager.GetGpuStateInternals(out var state);
            _cull.SetBuffer(_kernel, ShaderState, state);
            _cull.SetVector(EyePosition, new Vector4(eye.x, eye.y, eye.z, 1f));
            _cull.SetInt(FaceStride, total);
            foreach (var zone in _visible) zone.Cull(_kernel, _cull, null);
            _draw.Render(camera, eye, range, target, floor, floorMaterial, faces, true, minis, light, miniatureMaterial);
        }

        private bool CountsChanged(int meshCount)
        {
            for (int i = 0; i < meshCount; ++i)
                if (_counts[i] != _lastCounts[i]) return true;
            return false;
        }

        private void ResizeCatalog(int count)
        {
            _draw.Clear();
            _offsetBuffer?.Release();
            _template?.Dispose();
            _args?.Dispose();
            int capacity = (count + 63) / 64 * 64;
            _counts = new int[capacity];
            _lastCounts = new int[capacity];
            _offsets = new int[capacity];
            _initialArgs = new IndirectInstancingArgs[capacity * 6];
            int stride = GraphicsBuffer.IndirectDrawIndexedArgs.size;
            _template = new GraphicsBuffer(GraphicsBuffer.Target.CopySource, capacity * 6, stride);
            _args = new GraphicsBuffer(GraphicsBuffer.Target.IndirectArguments | GraphicsBuffer.Target.CopyDestination, capacity * 6, stride);
            _offsetBuffer = new ComputeBuffer(capacity, sizeof(int), ComputeBufferType.Structured);
            _cull.SetBuffer(_kernel, DrawArgs, _args);
            _cull.SetBuffer(_kernel, Offsets, _offsetBuffer);
            _layoutDirty = true;
        }

        private void RecordLayout(int meshCount, int faceStride, Material material)
        {
            _draw.Clear();
            int offset = 0;
            for (int i = 0; i < meshCount; ++i)
            {
                _offsets[i] = offset;
                if (_counts[i] == 0) continue;
                var renderer = PlaceableManager.GetAssetMeshRendererByGlobalIndex(i);
                var mesh = renderer.OccluderMesh != null ? renderer.OccluderMesh : renderer.Mesh;
                var args = new IndirectInstancingArgs(mesh, renderer.SubMeshIndex);
                for (int face = 0; face < 6; ++face)
                    _initialArgs[6 * i + face] = args;
                _draw.AddMesh(mesh, renderer.SubMeshIndex, material, i, offset, faceStride, _transforms, _args);
                offset += _counts[i];
            }
            _template.SetData(_initialArgs);
            _offsetBuffer.SetData(_offsets);
            Array.Copy(_counts, _lastCounts, meshCount);
            _layoutDirty = false;
        }

        public void Dispose()
        {
            _draw.Dispose();
            _transforms?.Release();
            _offsetBuffer?.Release();
            _template?.Dispose();
            _args?.Dispose();
            Object.Destroy(_cull);
        }
    }
}
