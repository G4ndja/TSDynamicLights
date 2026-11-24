using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicLights.Rendering
{
    internal sealed class LightRenderer : IDisposable
    {
        private readonly struct Candidate
        {
            public readonly LightEntry Light;
            public readonly Vector4 Rect;
            public readonly float Priority;

            public Candidate(LightEntry light, Vector4 rect, bool cached)
            {
                Light = light;
                Rect = rect;
                Priority = (rect.z - rect.x) * (rect.w - rect.y) * Mathf.Sqrt(light.Intensity) * (cached ? 1.15f : 1f);
            }
        }

        private static readonly int RectId = Shader.PropertyToID("_DLRect");
        private static readonly int PositionId = Shader.PropertyToID("_DLPositionRange");
        private static readonly int DirectionId = Shader.PropertyToID("_DLDirectionCone");
        private static readonly int ColorId = Shader.PropertyToID("_DLColor");
        private static readonly int ShadowId = Shader.PropertyToID("_DLShadow");
        private static readonly int ShadowMapId = Shader.PropertyToID("_DLShadowMap");
        private static readonly int InvProjId = Shader.PropertyToID("_DLInvProj");
        private static readonly int CameraToWorldId = Shader.PropertyToID("_DLCameraToWorld");
        private readonly Plane[] _planes = new Plane[6];
        private readonly List<Candidate> _visible = new List<Candidate>();
        private readonly List<Candidate> _shadowCandidates = new List<Candidate>();
        private readonly List<LightEntry> _selectedShadows = new List<LightEntry>();
        private readonly MaterialPropertyBlock _properties = new MaterialPropertyBlock();
        private readonly CommandBuffer _commands = new CommandBuffer { name = "TSDynamicLights deferred lighting" };
        private readonly Material _material;
        private Camera _attached;
        private IReadOnlyList<LightEntry> _lights;
        private ShadowCache _shadows;
        public int Visible => _visible.Count;
        public int Shadowed { get; private set; }

        public LightRenderer(Shader shader)
        {
            _material = new Material(shader);
            Camera.onPreRender += OnPreRender;
        }

        public void Render(Camera camera, IReadOnlyList<LightEntry> lights, ShadowCache shadows)
        {
            if (_attached != camera || !ReferenceEquals(_lights, lights)) _selectedShadows.Clear();
            _lights = lights;
            _shadows = shadows;
            if (camera == null || camera.actualRenderingPath != RenderingPath.DeferredShading || lights == null || lights.Count == 0)
            {
                _visible.Clear();
                _selectedShadows.Clear();
                Shadowed = 0;
                Attach(null);
                return;
            }

            // Execute shadow captures outside the main camera's rendering callback.
            // Selections come from its last render and retain their cached maps.
            shadows.Update(_selectedShadows);
            Attach(camera);
        }

        private void OnPreRender(Camera camera)
        {
            if (camera != _attached) return;
            _commands.Clear();
            _visible.Clear();
            _shadowCandidates.Clear();
            _selectedShadows.Clear();
            Shadowed = 0;

            GeometryUtility.CalculateFrustumPlanes(camera, _planes);
            foreach (var light in _lights)
            {
                if (!light.Enabled || light.Intensity <= 0f || light.Color.maxColorComponent <= 0f) continue;
                Bounds bounds = LightVolume.Bounds(light);
                if (!GeometryUtility.TestPlanesAABB(_planes, bounds) ||
                    !LightVolume.TryViewportBounds(camera, bounds, out Vector4 rect))
                    continue;

                var candidate = new Candidate(light, rect, _shadows.HasMap(light));
                _visible.Add(candidate);
                if (light.Shadows != ShadowMode.Off) _shadowCandidates.Add(candidate);
            }

            if (_visible.Count == 0) return;

            if (_shadowCandidates.Count > _shadows.Capacity)
                _shadowCandidates.Sort(ComparePriority);

            for (int i = 0; i < Math.Min(_shadows.Capacity, _shadowCandidates.Count); ++i)
                _selectedShadows.Add(_shadowCandidates[i].Light);

            _commands.SetRenderTarget(BuiltinRenderTextureType.CameraTarget);
            // Keep the projection in GPU depth space, including reversed Z.
            // The shader already accounts for the target's vertical orientation.
            _commands.SetGlobalMatrix(InvProjId, GL.GetGPUProjectionMatrix(camera.projectionMatrix, false).inverse);
            _commands.SetGlobalMatrix(CameraToWorldId, camera.cameraToWorldMatrix);
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            foreach (var item in _visible)
            {
                var light = item.Light;
                Vector3 pos = light.Position;
                Vector3 dir = light.Direction;
                var color = linear ? light.Color.linear : light.Color;
                float cos = light.Kind == LightKind.Spot ? Mathf.Cos(light.Angle * 0.5f * Mathf.Deg2Rad) : -2f;
                var map = light.Shadows == ShadowMode.Off ? null : _shadows.Map(light);
                if (map != null) Shadowed++;
                _properties.Clear();
                _properties.SetVector(RectId, item.Rect);
                _properties.SetVector(PositionId, new Vector4(pos.x, pos.y, pos.z, light.Range));
                _properties.SetVector(DirectionId, new Vector4(dir.x, dir.y, dir.z, cos));
                _properties.SetVector(ColorId, new Vector4(color.r, color.g, color.b, light.Intensity));
                _properties.SetVector(ShadowId, new Vector4(map == null ? 0 : (int)light.Shadows,
                    1f / _shadows.Resolution, light.EmitterRadius, 0f));
                if (map != null) _properties.SetTexture(ShadowMapId, map);
                _commands.DrawProcedural(Matrix4x4.identity, _material, 0, MeshTopology.Triangles, 6, 1, _properties);
            }
        }

        private static int ComparePriority(Candidate left, Candidate right)
        {
            int priority = right.Priority.CompareTo(left.Priority);
            return priority != 0 ? priority : string.CompareOrdinal(left.Light.Id, right.Light.Id);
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
