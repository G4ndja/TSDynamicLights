using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace TSDynamicLights.Rendering
{
    internal enum LightingBackend { Custom, Native }

    internal sealed class NativeLightRenderer
    {
        private readonly Func<float> _shadowDistanceProvider;
        private readonly Func<float> _lightDistanceProvider;
        private readonly Plane[] _planes = new Plane[6];
        private readonly Dictionary<LightEntry, Light> _instances = new Dictionary<LightEntry, Light>();
        private readonly HashSet<LightEntry> _seen = new HashSet<LightEntry>();
        private readonly List<LightEntry> _removed = new List<LightEntry>();
        private Light _torchTemplate;
        private bool _templateLoaded;

        public int Visible { get; private set; }
        public int Shadowed { get; private set; }

        public NativeLightRenderer(Func<float> shadowDistanceProvider, Func<float> lightDistanceProvider)
        {
            _shadowDistanceProvider = shadowDistanceProvider;
            _lightDistanceProvider = lightDistanceProvider;
        }

        public void Render(Camera camera, IReadOnlyList<LightEntry> lights)
        {
            if (camera == null || lights == null || lights.Count == 0)
            {
                Clear();
                return;
            }

            float shadowDistance = Mathf.Clamp(_shadowDistanceProvider(), 4f, 256f);
            float lightDistance = Mathf.Max(Mathf.Clamp(_lightDistanceProvider(), 8f, 512f), shadowDistance + 4f);
            Visible = Shadowed = 0;
            _seen.Clear();
            GeometryUtility.CalculateFrustumPlanes(camera, _planes);
            Vector3 cameraPosition = camera.transform.position;
            bool shadowsEnabled = QualitySettings.shadows != ShadowQuality.Disable && QualitySettings.shadowDistance > 0f;
            bool linear = QualitySettings.activeColorSpace == ColorSpace.Linear;
            bool legacyIntensity = linear && !GraphicsSettings.lightsUseLinearIntensity;
            float time = Time.unscaledTime;
            for (int i = 0; i < lights.Count; ++i)
            {
                var light = lights[i];
                _seen.Add(light);
                _instances.TryGetValue(light, out Light instance);
                if (!LightVolume.TryVisibleBounds(light, cameraPosition, _planes, lightDistance, out _, out float distance))
                {
                    if (instance != null && instance.enabled) instance.enabled = false;
                    continue;
                }

                float intensity = light.Intensity * LightVolume.LodWeight(distance, lightDistance, 12f);
                float shadowWeight = shadowsEnabled && light.Shadows != ShadowMode.Off
                    ? LightVolume.LodWeight(distance, shadowDistance, 8f) : 0f;
                if (shadowWeight < 0.05f) shadowWeight = 0f;
                if (instance == null) _instances[light] = instance = CreateLight();
                Apply(instance, light, time, linear, legacyIntensity, intensity, shadowWeight, distance, shadowDistance);
                Visible++;
                if (shadowWeight > 0f) Shadowed++;
            }

            _removed.Clear();
            foreach (var light in _instances.Keys)
                if (!_seen.Contains(light))
                    _removed.Add(light);
            foreach (var light in _removed)
            {
                Release(_instances[light]);
                _instances.Remove(light);
            }
        }

        private Light CreateLight()
        {
            if (!_templateLoaded)
            {
                var prefab = Resources.Load<GameObject>("CreatureTorch");
                if (prefab != null) _torchTemplate = prefab.GetComponent<Light>();
                _templateLoaded = true;
            }

            var host = new GameObject("TSDynamicLights Native Light") { hideFlags = HideFlags.HideInHierarchy };
            if (_torchTemplate != null) host.layer = _torchTemplate.gameObject.layer;
            var light = host.AddComponent<Light>();
            light.enabled = false;
            light.cullingMask = _torchTemplate != null ? _torchTemplate.cullingMask
                : ~LayerMask.GetMask("OffscreenUiCapture", "GameMatNoCreatureLights", "TileAndPropsNoCreatureLights");
            light.shadowBias = _torchTemplate != null ? _torchTemplate.shadowBias : 0.05f;
            light.shadowNormalBias = _torchTemplate != null ? _torchTemplate.shadowNormalBias : 0.4f;
            light.shadowNearPlane = _torchTemplate != null ? _torchTemplate.shadowNearPlane : 0.2f;
            light.useViewFrustumForShadowCasterCull = _torchTemplate == null || _torchTemplate.useViewFrustumForShadowCasterCull;
            light.renderMode = LightRenderMode.Auto;
            return light;
        }

        private static void Apply(Light instance, LightEntry light, float time, bool linear, bool legacyIntensity,
            float intensity, float shadowWeight, float distance, float shadowDistance)
        {
            bool spot = light.Kind == LightKind.Spot;
            var type = spot ? LightType.Spot : LightType.Point;
            if (instance.type != type) instance.type = type;

            Vector3 position = light.Position;
            Color workingColor = linear ? light.Color.linear : light.Color;
            if (light.IsTorch)
            {
                TorchFlicker.Sample(light, time, workingColor, linear, out Vector3 offset,
                    out Color flickerColor, out float flickerIntensity);
                position += offset;
                workingColor = flickerColor;
                intensity *= flickerIntensity;
            }

            CalibrateOutput(spot, light.Range, light.Angle, linear, legacyIntensity,
                out float nativeRange, out float nativeAngle, ref workingColor, ref intensity);

            if (spot && instance.spotAngle != nativeAngle) instance.spotAngle = nativeAngle;
            if (instance.range != nativeRange) instance.range = nativeRange;

            var transform = instance.transform;
            var rotation = spot ? light.Rotation : Quaternion.identity;
            if (transform.position != position || transform.rotation != rotation)
                transform.SetPositionAndRotation(position, rotation);
            if (instance.color != workingColor) instance.color = workingColor;
            if (instance.intensity != intensity) instance.intensity = intensity;

            // The shared PCSS preference maps to Unity's soft preset in this backend;
            // step shadow map resolution down on distant lights to avoid 6-face full-res waste.
            var shadows = shadowWeight <= 0f ? LightShadows.None
                : light.Shadows == ShadowMode.Hard ? LightShadows.Hard : LightShadows.Soft;
            if (instance.shadows != shadows) instance.shadows = shadows;
            if (shadowWeight > 0f)
            {
                var shadowRes = distance > shadowDistance * 0.55f ? LightShadowResolution.Low
                    : (distance > shadowDistance * 0.25f ? LightShadowResolution.Medium : LightShadowResolution.FromQualitySettings);
                if (instance.shadowResolution != shadowRes) instance.shadowResolution = shadowRes;
            }
            if (instance.shadowStrength != shadowWeight) instance.shadowStrength = shadowWeight;
            if (!instance.enabled) instance.enabled = true;
        }

        internal static void CalibrateOutput(bool spot, float range, float angle, bool linear, bool legacyIntensity,
            out float nativeRange, out float nativeAngle, ref Color color, ref float intensity)
        {
            // Unity's _LightTextureB0 attenuates by 1 / (1 + 25 * d^2 / R_u^2), whereas Custom
            // attenuates in world meters by (1 - d^2 / R^2)^2 / (1 + 0.24 * d^2), and Unity's
            // Standard PBR BRDF (DisneyDiffuse + PI-scaled GGX) reflects ~1.28x more energy.
            // Match both the spatial falloff width (R_u) and total reflected energy for Point and Spot.
            float r2 = range * range;
            if (spot)
            {
                nativeRange = range * 0.95f;
                nativeAngle = angle * 0.95f;
                intensity *= Mathf.Min(1.05f, 2.05f / (1f + 0.031f * r2));
            }
            else
            {
                nativeRange = Mathf.Clamp(4.75f / Mathf.Sqrt(0.24f + 2.4f / r2), range * 0.50f, range * 1.05f);
                nativeAngle = angle;
                intensity *= Mathf.Min(1.10f, 0.76f * (1f + 6.4f / (2f + r2)));
            }

            if (!linear) return;
            if (!legacyIntensity)
            {
                color = color.gamma;
                return;
            }

            // Unity's legacy linear mode decodes GammaToLinearSpace(color * intensity).
            // Encode the desired linear radiance, then split into a unit sRGB tint and scalar.
            Color encoded = (color * intensity).gamma;
            intensity = encoded.maxColorComponent;
            color = intensity > 0f
                ? new Color(encoded.r / intensity, encoded.g / intensity, encoded.b / intensity)
                : Color.black;
        }

        public void Clear()
        {
            if (_instances.Count == 0 && _seen.Count == 0) return;
            foreach (var instance in _instances.Values) Release(instance);
            _instances.Clear();
            _seen.Clear();
            _removed.Clear();
            Visible = Shadowed = 0;
        }

        private static void Release(Light light)
        {
            if (light == null) return;
            light.enabled = false;
            UnityEngine.Object.Destroy(light.gameObject);
        }
    }
}
