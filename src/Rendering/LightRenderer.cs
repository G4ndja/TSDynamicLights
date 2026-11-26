using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicLights.Rendering
{
    internal sealed class LightRenderer : IDisposable
    {
        private readonly struct VisibleLight
        {
            public readonly LightEntry Light;
            public readonly Vector4 Rect;
            public readonly float LightWeight;
            public readonly float ShadowWeight;
            public readonly RenderTexture Map;
            public readonly Vector3 ShadowOrigin;

            public VisibleLight(LightEntry light, Vector4 rect, float lightWeight, float shadowWeight,
                RenderTexture map, Vector3 shadowOrigin)
            {
                Light = light;
                Rect = rect;
                LightWeight = lightWeight;
                ShadowWeight = shadowWeight;
                Map = map;
                ShadowOrigin = shadowOrigin;
            }
        }

        private static readonly int RectId = Shader.PropertyToID("_DLRect");
        private static readonly int PositionId = Shader.PropertyToID("_DLPositionRange");
        private static readonly int DirectionId = Shader.PropertyToID("_DLDirectionCone");
        private static readonly int ColorId = Shader.PropertyToID("_DLColor");
        private static readonly int ShadowId = Shader.PropertyToID("_DLShadow");
        private static readonly int ShadowMapId = Shader.PropertyToID("_DLShadowMap");
        private static readonly int TorchOffsetId = Shader.PropertyToID("_DLTorchOffset");
        private static readonly int InvProjId = Shader.PropertyToID("_DLInvProj");
        private static readonly int CameraToWorldId = Shader.PropertyToID("_DLCameraToWorld");
        private static readonly int ReceiverMaskId = Shader.PropertyToID("_DLMiniatureReceivers");
        private static readonly int ReceiverMaskActiveId = Shader.PropertyToID("_DLReceiversActive");
        private static readonly int ReceiverSizeId = Shader.PropertyToID("_DLReceiverSize");
        private readonly Plane[] _planes = new Plane[6];
        private readonly List<VisibleLight> _visible = new List<VisibleLight>();
        private readonly List<LightEntry> _selectedShadows = new List<LightEntry>();
        private readonly List<MiniatureCasters.LightCoverage> _receiverLights = new List<MiniatureCasters.LightCoverage>();
        private readonly MaterialPropertyBlock _properties = new MaterialPropertyBlock();
        private readonly CommandBuffer _commands = new CommandBuffer { name = "TSDynamicLights deferred lighting" };
        private readonly Material _material;
        private readonly float _shadowDistance;
        private readonly float _lightDistance;
        private Camera _attached;
        private IReadOnlyList<LightEntry> _lights;
        private ShadowCache _shadows;
        private bool _hasSelectionSample;
        public int Visible => _visible.Count;
        public int Shadowed { get; private set; }

        public LightRenderer(Shader shader, float shadowDistance, float lightDistance)
        {
            _material = new Material(shader);
            _shadowDistance = shadowDistance;
            _lightDistance = Mathf.Max(lightDistance, shadowDistance + 4f);
            Camera.onPreRender += OnPreRender;
        }

        public void Render(Camera camera, IReadOnlyList<LightEntry> lights, ShadowCache shadows)
        {
            bool listChanged = _attached != camera || !ReferenceEquals(_lights, lights);
            _lights = lights;
            _shadows = shadows;
            if (camera == null || camera.actualRenderingPath != RenderingPath.DeferredShading || lights == null || lights.Count == 0)
            {
                _visible.Clear();
                _selectedShadows.Clear();
                _hasSelectionSample = false;
                Shadowed = 0;
                shadows.Update(_selectedShadows, _material);
                Attach(null);
                return;
            }

            // Execute shadow captures outside the main camera's rendering callback.
            // Seed selection immediately on first frame or snapshot replacement so players
            // never experience a 1-frame shadowless flash when receiving updates.
            Vector3 cameraPosition = camera.transform.position;
            if (listChanged || !_hasSelectionSample)
            {
                _selectedShadows.Clear();
                GeometryUtility.CalculateFrustumPlanes(camera, _planes);
                foreach (var light in lights)
                {
                    if (light.Shadows == ShadowMode.Off) continue;
                    if (!LightVolume.TryVisibleBounds(light, cameraPosition, _planes, _lightDistance, out Bounds bounds, out float distance))
                        continue;
                    if (LightVolume.LodWeight(distance, _shadowDistance, 8f) <= 0f) continue;
                    if (!LightVolume.TryViewportBounds(camera, bounds, out _)) continue;
                    _selectedShadows.Add(light);
                }
                _hasSelectionSample = true;
            }
            else
            {
                for (int i = _selectedShadows.Count - 1; i >= 0; --i)
                {
                    LightEntry light = _selectedShadows[i];
                    float limit = _shadowDistance + light.Range;
                    if (!light.Enabled || light.Shadows == ShadowMode.Off ||
                        (cameraPosition - light.Position).sqrMagnitude >= limit * limit)
                        _selectedShadows.RemoveAt(i);
                }
            }
            shadows.Update(_selectedShadows, _material);
            Attach(camera);
        }

        private void OnPreRender(Camera camera)
        {
            if (camera != _attached) return;
            _commands.Clear();
            _visible.Clear();
            _selectedShadows.Clear();
            _receiverLights.Clear();
            _hasSelectionSample = true;
            Shadowed = 0;

            GeometryUtility.CalculateFrustumPlanes(camera, _planes);
            Vector3 cameraPosition = camera.transform.position;
            foreach (var light in _lights)
            {
                if (!LightVolume.TryVisibleBounds(light, cameraPosition, _planes, _lightDistance,
                        out Bounds bounds, out float distance) ||
                    !LightVolume.TryViewportBounds(camera, bounds, out Vector4 rect))
                    continue;

                float lightWeight = LightVolume.LodWeight(distance, _lightDistance, 12f);
                float shadowWeight = light.Shadows == ShadowMode.Off ? 0f
                    : LightVolume.LodWeight(distance, _shadowDistance, 8f);
                Vector3 shadowOrigin = default;
                var map = shadowWeight > 0f ? _shadows.Map(light, out shadowOrigin) : null;
                if (map != null)
                {
                    Shadowed++;
                    _receiverLights.Add(new MiniatureCasters.LightCoverage(light));
                }
                _visible.Add(new VisibleLight(light, rect, lightWeight, shadowWeight, map, shadowOrigin));
                if (shadowWeight > 0f) _selectedShadows.Add(light);
            }

            if (_visible.Count == 0) return;

            bool mask = _shadows.Miniatures.CollectReceivers(_planes, _receiverLights);
            _commands.SetGlobalFloat(ReceiverMaskActiveId, mask ? 1f : 0f);
            if (mask)
            {
                int width = camera.scaledPixelWidth, height = camera.scaledPixelHeight;
                _commands.GetTemporaryRT(ReceiverMaskId, width, height, 0, FilterMode.Point, RenderTextureFormat.R8);
                _commands.SetRenderTarget(ReceiverMaskId);
                _commands.ClearRenderTarget(false, true, Color.clear);
                _commands.SetGlobalVector(ReceiverSizeId, new Vector4(1f / width, 1f / height, 0f, 0f));
                _shadows.Miniatures.RecordReceivers(_commands, _material);
            }
            _commands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            // Keep the projection in GPU depth space, including reversed Z.
            // The shader already accounts for the target's vertical orientation.
            _commands.SetGlobalMatrix(InvProjId, GL.GetGPUProjectionMatrix(camera.projectionMatrix, false).inverse);
            _commands.SetGlobalMatrix(CameraToWorldId, camera.cameraToWorldMatrix);
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            float time = Time.unscaledTime;
            foreach (var item in _visible)
            {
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
                _properties.Clear();
                _properties.SetVector(RectId, item.Rect);
                _properties.SetVector(PositionId, new Vector4(pos.x, pos.y, pos.z, light.Range));
                _properties.SetVector(DirectionId, new Vector4(dir.x, dir.y, dir.z, cos));
                _properties.SetVector(ColorId, new Vector4(color.r, color.g, color.b, intensity));
                _properties.SetVector(ShadowId, new Vector4(map == null ? 0 : (int)light.Shadows,
                    1f / _shadows.Resolution, light.EmitterRadius, 1f - item.ShadowWeight));
                Vector3 delta = torch && map != null ? pos - item.ShadowOrigin : Vector3.zero;
                _properties.SetVector(TorchOffsetId, new Vector4(delta.x, delta.y, delta.z,
                    torch && map != null ? 1f : 0f));
                if (map != null) _properties.SetTexture(ShadowMapId, map);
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
            UnityEngine.Object.Destroy(_material);
        }
    }
}
