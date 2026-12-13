using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicLights.Rendering
{
    internal sealed class LightRenderer : IDisposable
    {
        private readonly struct PreparedLight
        {
            public readonly LightEntry Light;
            public readonly Vector4 Rect;
            public readonly float LightWeight;
            public readonly float ShadowWeight;

            public PreparedLight(LightEntry light, Vector4 rect, float lightWeight, float shadowWeight)
            {
                Light = light;
                Rect = rect;
                LightWeight = lightWeight;
                ShadowWeight = shadowWeight;
            }
        }

        private readonly struct VisibleLight
        {
            public readonly LightEntry Light;
            public readonly Vector4 Rect;
            public readonly float LightWeight;
            public readonly float ShadowWeight;
            public readonly RenderTexture Map;
            public readonly RenderTexture MiniatureMap;
            public readonly int MiniatureFaceMask;
            public readonly Vector3 ShadowOrigin;

            public VisibleLight(LightEntry light, Vector4 rect, float lightWeight, float shadowWeight,
                RenderTexture map, RenderTexture miniatureMap, int miniatureFaceMask, Vector3 shadowOrigin)
            {
                Light = light;
                Rect = rect;
                LightWeight = lightWeight;
                ShadowWeight = shadowWeight;
                Map = map;
                MiniatureMap = miniatureMap;
                MiniatureFaceMask = miniatureFaceMask;
                ShadowOrigin = shadowOrigin;
            }
        }

        private static readonly int RectId = Shader.PropertyToID("_DLRect");
        private static readonly int PositionId = Shader.PropertyToID("_DLPositionRange");
        private static readonly int DirectionId = Shader.PropertyToID("_DLDirectionCone");
        private static readonly int ColorId = Shader.PropertyToID("_DLColor");
        private static readonly int ShadowId = Shader.PropertyToID("_DLShadow");
        private static readonly int ShadowMapId = Shader.PropertyToID("_DLShadowMap");
        private static readonly int MiniatureShadowId = Shader.PropertyToID("_DLMiniatureShadow");
        private static readonly int MiniatureShadowMapId = Shader.PropertyToID("_DLMiniatureShadowMap");
        private static readonly int TorchOffsetId = Shader.PropertyToID("_DLTorchOffset");
        private static readonly int InvViewProjId = Shader.PropertyToID("_DLInvViewProj");
        private static readonly int ReceiverMaskId = Shader.PropertyToID("_DLMiniatureReceivers");
        private static readonly int ReceiverMaskActiveId = Shader.PropertyToID("_DLReceiversActive");
        private static readonly int ReceiverSizeId = Shader.PropertyToID("_DLReceiverSize");
        private readonly RenderTextureFormat _maskFormat = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.R8)
            ? RenderTextureFormat.R8 : RenderTextureFormat.ARGB32;
        private readonly Plane[] _planes = new Plane[6];
        private readonly List<PreparedLight> _prepared = new List<PreparedLight>();
        private readonly List<VisibleLight> _visible = new List<VisibleLight>();
        private readonly List<ShadowCandidate> _selectedShadows = new List<ShadowCandidate>();
        private readonly List<MiniatureCasters.LightCoverage> _receiverLights = new List<MiniatureCasters.LightCoverage>();
        private readonly MaterialPropertyBlock _properties = new MaterialPropertyBlock();
        private readonly CommandBuffer _commands = new CommandBuffer { name = "TSDynamicLights deferred lighting" };
        private readonly Material _material;
        private readonly Cubemap _emptyCube;
        private readonly Func<float> _shadowDistanceProvider;
        private readonly Func<float> _lightDistanceProvider;
        private Camera _attached;
        private IReadOnlyList<LightEntry> _lights;
        private ShadowCache _shadows;
        private int _preparedFrame = -1;
        private Matrix4x4 _preparedView, _preparedProj;
        public int Visible => _visible.Count;
        public int Shadowed { get; private set; }

        public LightRenderer(Shader shader, Func<float> shadowDistanceProvider, Func<float> lightDistanceProvider)
        {
            _material = new Material(shader);
            _emptyCube = new Cubemap(1, TextureFormat.RFloat, false)
            {
                name = "Dynamic Lights empty cubemap",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave
            };
            var clear = new[] { new Color(1e6f, 0f, 0f, 0f) };
            for (int f = 0; f < 6; ++f) _emptyCube.SetPixels(clear, (CubemapFace)f);
            _emptyCube.Apply(false, true);

            _shadowDistanceProvider = shadowDistanceProvider;
            _lightDistanceProvider = lightDistanceProvider;
            Camera.onPreRender += OnPreRender;
        }

        private void GetDistances(out float shadowDistance, out float lightDistance)
        {
            shadowDistance = Mathf.Clamp(_shadowDistanceProvider(), 4f, 256f);
            lightDistance = Mathf.Max(Mathf.Clamp(_lightDistanceProvider(), 8f, 512f), shadowDistance + 4f);
        }

        private void CollectVisible(Camera camera, IReadOnlyList<LightEntry> lights, bool collectShadows)
        {
            _prepared.Clear();
            if (collectShadows) _selectedShadows.Clear();

            GetDistances(out float shadowDistance, out float lightDistance);
            GeometryUtility.CalculateFrustumPlanes(camera, _planes);
            Vector3 cameraPosition = camera.transform.position;
            Matrix4x4 view = camera.worldToCameraMatrix;
            Matrix4x4 proj = camera.projectionMatrix;
            Matrix4x4 viewProj = proj * view;
            float near = camera.nearClipPlane;
            bool ortho = camera.orthographic;
            _preparedView = view;
            _preparedProj = proj;
            _preparedFrame = Time.frameCount;

            for (int i = 0; i < lights.Count; ++i)
            {
                var light = lights[i];
                if (!LightVolume.TryVisibleBounds(light, cameraPosition, _planes, lightDistance,
                        out Bounds bounds, out float distance) ||
                    !LightVolume.TryViewportBounds(view, proj, viewProj, near, ortho, bounds, light.Kind == LightKind.Point, out Vector4 rect))
                    continue;

                float lightWeight = LightVolume.LodWeight(distance, lightDistance, 12f);
                float shadowWeight = light.Shadows == ShadowMode.Off ? 0f
                    : LightVolume.LodWeight(distance, shadowDistance, 8f);
                _prepared.Add(new PreparedLight(light, rect, lightWeight, shadowWeight));
                if (collectShadows && shadowWeight > 0f)
                    _selectedShadows.Add(new ShadowCandidate(light, rect));
            }
        }

        public void Render(Camera camera, IReadOnlyList<LightEntry> lights, ShadowCache shadows)
        {
            _lights = lights;
            _shadows = shadows;
            if (camera == null || camera.actualRenderingPath != RenderingPath.DeferredShading || lights == null || lights.Count == 0)
            {
                if (_attached != null) _commands.Clear();
                _prepared.Clear();
                _visible.Clear();
                _receiverLights.Clear();
                _selectedShadows.Clear();
                _preparedFrame = -1;
                Shadowed = 0;
                shadows.Update(null, null, _selectedShadows, _material);
                Attach(null);
                return;
            }

            // Compute exact current-frame camera frustum and projected viewport rectangles once in LateUpdate
            // so ShadowCache captures newly visible faces and OnPreRender reuses the exact projection results.
            CollectVisible(camera, lights, collectShadows: true);
            shadows.Update(camera, _planes, _selectedShadows, _material);
            Attach(camera);
        }

        private void OnPreRender(Camera camera)
        {
            if (camera != _attached || _lights == null || _shadows == null) return;
            _commands.Clear();
            _visible.Clear();
            _receiverLights.Clear();
            Shadowed = 0;

            Matrix4x4 view = camera.worldToCameraMatrix;
            Matrix4x4 proj = camera.projectionMatrix;
            if (_preparedFrame != Time.frameCount || view != _preparedView || proj != _preparedProj)
                CollectVisible(camera, _lights, collectShadows: false);

            for (int i = 0; i < _prepared.Count; ++i)
            {
                var item = _prepared[i];
                Vector3 shadowOrigin = default;
                RenderTexture miniMap = null;
                int miniFaces = 0;
                var map = item.ShadowWeight > 0f
                    ? _shadows.Map(item.Light, out shadowOrigin, out miniMap, out miniFaces)
                    : null;
                if (map != null)
                {
                    Shadowed++;
                    if (miniFaces != 0)
                        _receiverLights.Add(new MiniatureCasters.LightCoverage(item.Light));
                }
                _visible.Add(new VisibleLight(item.Light, item.Rect, item.LightWeight, item.ShadowWeight,
                    map, miniMap, miniFaces, shadowOrigin));
            }

            if (_visible.Count == 0) return;

            bool mask = _shadows.Miniatures.CollectReceivers(_planes, _receiverLights);
            _commands.SetGlobalFloat(ReceiverMaskActiveId, mask ? 1f : 0f);
            if (mask)
            {
                int width = Mathf.Max(1, camera.scaledPixelWidth), height = Mathf.Max(1, camera.scaledPixelHeight);
                _commands.GetTemporaryRT(ReceiverMaskId, width, height, 0, FilterMode.Point, _maskFormat);
                _commands.SetRenderTarget(ReceiverMaskId);
                _commands.ClearRenderTarget(false, true, Color.clear);
                _commands.SetGlobalVector(ReceiverSizeId, new Vector4(1f / width, 1f / height, 0f, 0f));
                _shadows.Miniatures.RecordReceivers(_commands, _material);
            }
            _commands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            // Combine cameraToWorld * inverse(GPUProjection) once per frame on CPU so LightPixel does 1 matrix multiply instead of 2.
            Matrix4x4 invViewProj = camera.cameraToWorldMatrix * GL.GetGPUProjectionMatrix(proj, false).inverse;
            _commands.SetGlobalMatrix(InvViewProjId, invViewProj);
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            float time = Time.unscaledTime;
            for (int i = 0; i < _visible.Count; ++i)
            {
                var item = _visible[i];
                var light = item.Light;
                Vector3 pos = light.Position;
                Vector3 dir = light.Direction;
                var color = linear ? light.Color.linear : light.Color;
                float intensity = light.Intensity * item.LightWeight;
                bool torch = light.IsTorch;
                if (torch)
                {
                    TorchFlicker.Sample(light.Id, time, color, linear, out Vector3 torchOffset, out Color flickerColor,
                        out float flickerIntensity);
                    pos += torchOffset;
                    color = flickerColor;
                    intensity *= flickerIntensity;
                }
                float cos = light.Kind == LightKind.Spot ? Mathf.Cos(light.Angle * 0.5f * Mathf.Deg2Rad) : -2f;
                var map = item.Map;
                var miniMap = item.MiniatureMap;
                int miniMask = miniMap != null ? item.MiniatureFaceMask : 0;
                float invMapRes = map != null ? 1f / map.width : 1f / _shadows.Resolution;
                _properties.Clear();
                _properties.SetVector(RectId, item.Rect);
                _properties.SetVector(PositionId, new Vector4(pos.x, pos.y, pos.z, light.Range));
                _properties.SetVector(DirectionId, new Vector4(dir.x, dir.y, dir.z, cos));
                _properties.SetVector(ColorId, new Vector4(color.r, color.g, color.b, intensity));
                _properties.SetVector(ShadowId, new Vector4(map == null ? 0 : (int)light.Shadows,
                    invMapRes, light.EmitterRadius, 1f - item.ShadowWeight));
                _properties.SetVector(MiniatureShadowId, new Vector4(
                    miniMap != null ? 2f / miniMap.width : 0f,
                    miniMask,
                    miniMap != null ? miniMap.width : 1f,
                    0f));
                Vector3 delta = torch && map != null ? pos - item.ShadowOrigin : Vector3.zero;
                _properties.SetVector(TorchOffsetId, new Vector4(delta.x, delta.y, delta.z,
                    torch && map != null ? 1f : 0f));
                _properties.SetTexture(ShadowMapId, map != null ? (Texture)map : _emptyCube);
                _properties.SetTexture(MiniatureShadowMapId, miniMap != null ? (Texture)miniMap : _emptyCube);
                _commands.DrawProcedural(Matrix4x4.identity, _material, 0, MeshTopology.Triangles, 6, 1, _properties);
            }
            if (mask) _commands.ReleaseTemporaryRT(ReceiverMaskId);
        }

        private void Attach(Camera camera)
        {
            if (_attached == camera) return;
            if (_attached != null) _attached.RemoveCommandBuffer(CameraEvent.AfterFinalPass, _commands);
            _attached = camera;
            if (_attached != null)
            {
                _attached.depthTextureMode |= DepthTextureMode.Depth;
                _attached.AddCommandBuffer(CameraEvent.AfterFinalPass, _commands);
            }
        }

        public void Dispose()
        {
            Camera.onPreRender -= OnPreRender;
            Attach(null);
            _commands.Release();
            if (_emptyCube != null) UnityEngine.Object.Destroy(_emptyCube);
            UnityEngine.Object.Destroy(_material);
        }
    }
}
