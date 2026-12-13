using System;
using Newtonsoft.Json;
using UnityEngine;

namespace TSDynamicLights
{
    internal enum LightKind { Point, Spot }
    internal enum ShadowMode { Off, Hard, Pcss }

    [Serializable]
    internal sealed class LightEntry
    {
        private const float DefaultEmitterRadius = 0.05f;

        public string Id;
        [JsonIgnore] internal TorchFlicker.Motion Motion;

        [JsonIgnore] public float DefaultHeight => Kind == LightKind.Spot ? 3f : 1.25f;
        [JsonIgnore] public float DefaultIntensity => Kind == LightKind.Spot ? 12f : 5f;
        [JsonIgnore] public float DefaultRange => Kind == LightKind.Spot ? 15f : 10f;
        public string Name;
        public LightKind Kind;
        public ShadowMode Shadows = ShadowMode.Pcss;
        public ShadowMode PreferredShadowMode = ShadowMode.Pcss;
        public bool Enabled = true;
        public bool Torch;
        public Vector3 Anchor;
        public Vector3 Direction = Vector3.down;
        public Vector3 Up;
        public float Height = 1.25f;
        public float Range = 10f;
        public float Intensity = 5f;
        public float Angle = 55f;
        public float EmitterRadius = DefaultEmitterRadius;
        public Color Color = new Color(1f, 0.79f, 0.55f);

        [JsonIgnore]
        public Vector3 Position => Anchor + Vector3.up * Height;

        [JsonIgnore]
        public bool IsTorch => Kind == LightKind.Point && Torch;

        [JsonIgnore]
        public float MaxIntensity => Kind == LightKind.Spot ? 128f : 32f;

        [JsonIgnore]
        public Quaternion Rotation
        {
            get
            {
                Vector3 up = Vector3.ProjectOnPlane(Up, Direction);
                if (up.sqrMagnitude < 0.0001f)
                    up = Mathf.Abs(Direction.y) < 0.999f ? Vector3.up
                        : (Direction.y < 0f ? Vector3.forward : Vector3.back);
                return Quaternion.LookRotation(Direction, up);
            }
        }

        public void SetRotation(Quaternion rotation)
        {
            Vector3 dir = rotation * Vector3.forward;
            Direction = dir.sqrMagnitude > 0.0001f ? dir.normalized : Vector3.down;
            Vector3 up = Vector3.ProjectOnPlane(rotation * Vector3.up, Direction);
            Up = up.sqrMagnitude > 0.0001f ? up.normalized : Vector3.zero;
        }

        public void Aim(Vector3 direction) =>
            SetRotation(Quaternion.FromToRotation(Direction, direction) * Rotation);

        public void SetShadowCasting(bool casts)
        {
            if (casts)
                Shadows = PreferredShadowMode == ShadowMode.Hard ? ShadowMode.Hard : ShadowMode.Pcss;
            else if (Shadows != ShadowMode.Off)
            {
                PreferredShadowMode = Shadows;
                Shadows = ShadowMode.Off;
            }
        }

        public void SetShadowMode(ShadowMode mode)
        {
            PreferredShadowMode = mode;
            Shadows = mode;
        }

        internal LightEntry Clone()
        {
            var copy = new LightEntry { Id = Id };
            copy.Apply(this);
            return copy;
        }

        internal void Apply(LightEntry snapshot)
        {
            Name = snapshot.Name;
            Kind = snapshot.Kind;
            Shadows = snapshot.Shadows;
            PreferredShadowMode = snapshot.PreferredShadowMode;
            Enabled = snapshot.Enabled;
            Torch = snapshot.Torch;
            Anchor = snapshot.Anchor;
            Direction = snapshot.Direction;
            Up = snapshot.Up;
            Height = snapshot.Height;
            Range = snapshot.Range;
            Intensity = snapshot.Intensity;
            Angle = snapshot.Angle;
            EmitterRadius = snapshot.EmitterRadius;
            Color = snapshot.Color;
        }

        public void Normalize()
        {
            if (string.IsNullOrEmpty(Id)) Id = Guid.NewGuid().ToString("N");
            if (string.IsNullOrWhiteSpace(Name)) Name = Kind == LightKind.Spot ? "Прожектор" : "Точечный свет";
            if (Name.Length > 48) Name = Name.Substring(0, 48);
            if (!Finite(Anchor)) Anchor = Vector3.zero;
            Direction = Finite(Direction) && Direction.sqrMagnitude > 0.0001f ? Direction.normalized : Vector3.down;
            Up = Finite(Up) ? Vector3.ProjectOnPlane(Up, Direction).normalized : Vector3.zero;
            Height = Clamp(Height, -3f, 16f, DefaultHeight);
            Range = Clamp(Range, 0.75f, 48f, DefaultRange);
            Intensity = Clamp(Intensity, 0f, MaxIntensity, DefaultIntensity);
            Angle = Clamp(Angle, 12f, 120f, 55f);
            EmitterRadius = Clamp(EmitterRadius, 0.03f, 0.9f, DefaultEmitterRadius);
            Color = new Color(Clamp(Color.r, 0f, 1f, 1f), Clamp(Color.g, 0f, 1f, 1f), Clamp(Color.b, 0f, 1f, 1f));
            if (Kind != LightKind.Spot) Kind = LightKind.Point;
            if (Kind == LightKind.Spot) Torch = false;
            if (Shadows < ShadowMode.Off || Shadows > ShadowMode.Pcss) Shadows = ShadowMode.Hard;
            if (Shadows != ShadowMode.Off)
                PreferredShadowMode = Shadows;
            else if (PreferredShadowMode != ShadowMode.Hard)
                PreferredShadowMode = ShadowMode.Pcss;
        }

        private static float Clamp(float value, float min, float max, float initial) =>
            float.IsNaN(value) || float.IsInfinity(value) ? initial : Mathf.Clamp(value, min, max);

        private static bool Finite(Vector3 v) =>
            Mathf.Abs(v.x) <= 16384f && Mathf.Abs(v.y) <= 16384f && Mathf.Abs(v.z) <= 16384f;
    }

    internal static class LightVolume
    {
        private static readonly Vector3[] FaceAxes =
        {
            Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back
        };
        private static readonly Vector3[] FaceTangentU =
        {
            Vector3.back, Vector3.forward, Vector3.right, Vector3.right, Vector3.right, Vector3.left
        };
        private static readonly Vector3[] FaceTangentV =
        {
            Vector3.down, Vector3.down, Vector3.forward, Vector3.back, Vector3.down, Vector3.down
        };

        public static bool TryVisibleBounds(LightEntry light, Vector3 cameraPosition, Plane[] planes,
            float lightDistance, out Bounds bounds, out float distance)
        {
            bounds = default;
            distance = 0f;
            if (!light.Enabled || light.Intensity <= 0f || light.Color.maxColorComponent <= 0f) return false;

            float distanceSq = (cameraPosition - light.Position).sqrMagnitude;
            float limit = lightDistance + light.Range;
            if (distanceSq >= limit * limit) return false;

            bounds = Bounds(light);
            if (light.IsTorch) bounds.Expand(2f * TorchFlicker.MotionRadius);
            if (!GeometryUtility.TestPlanesAABB(planes, bounds)) return false;

            distance = Mathf.Max(0f, Mathf.Sqrt(distanceSq) - light.Range);
            return true;
        }

        public static float LodWeight(float distance, float cutoff, float maxFade) =>
            Mathf.Clamp01((cutoff - distance) / Mathf.Min(maxFade, cutoff * 0.15f));

        public static Bounds Bounds(LightEntry light) => Bounds(light, light.Position);

        public static Bounds Bounds(LightEntry light, Vector3 position)
        {
            float range = light.Range;
            if (light.Kind == LightKind.Point)
                return new Bounds(position, Vector3.one * (2f * range));

            Vector3 axis = light.Direction;
            float angle = light.Angle * 0.5f * Mathf.Deg2Rad;
            float cos = Mathf.Cos(angle);
            float sin = Mathf.Sin(angle);
            var extents = new Vector3(Extent(axis.x), Extent(axis.y), Extent(axis.z));
            var negatives = new Vector3(Extent(-axis.x), Extent(-axis.y), Extent(-axis.z));
            var bounds = new Bounds();
            bounds.SetMinMax(position - negatives, position + extents);
            return bounds;

            float Extent(float dot)
            {
                if (dot >= cos) return range;
                return range * Mathf.Max(0f, dot * cos + Mathf.Sqrt(Mathf.Max(0f, 1f - dot * dot)) * sin);
            }
        }

        public static int ShadowFaces(LightEntry light)
        {
            if (light.Kind == LightKind.Point) return 63;

            // A cubemap face extends 54.74 degrees from its centre to its corners.
            // Keep adjacent faces available for the widest PCSS footprint at 256 px.
            float limit = Mathf.Cos(Mathf.Min(180f, light.Angle * 0.5f + 60f) * Mathf.Deg2Rad);
            int mask = 0;
            for (int face = 0; face < FaceAxes.Length; ++face)
                if (Vector3.Dot(light.Direction, FaceAxes[face]) >= limit)
                    mask |= 1 << face;
            return mask;
        }

        // Exact 5-vertex convex pyramid vs camera frustum cull: any cubemap face pyramid (padded for
        // PCSS kernel + torch sway) lying completely outside a frustum plane can never be sampled on screen.
        public static int VisibleShadowFaces(Plane[] cameraPlanes, LightEntry light, Vector3 origin)
        {
            int mask = ShadowFaces(light);
            if (cameraPlanes == null || cameraPlanes.Length < 6) return mask;

            const float kernelTangent = 1.14f;
            float reach = light.Range + (light.IsTorch ? TorchFlicker.MotionRadius * 2f + 0.06f : 0.06f);
            for (int face = 0; face < 6; ++face)
            {
                int bit = 1 << face;
                if ((mask & bit) == 0) continue;

                Vector3 axis = FaceAxes[face] * reach;
                Vector3 u = FaceTangentU[face] * (reach * kernelTangent);
                Vector3 v = FaceTangentV[face] * (reach * kernelTangent);
                Vector3 c0 = origin + axis - u - v;
                Vector3 c1 = origin + axis + u - v;
                Vector3 c2 = origin + axis - u + v;
                Vector3 c3 = origin + axis + u + v;

                bool culled = false;
                for (int p = 0; p < 6; ++p)
                {
                    Plane plane = cameraPlanes[p];
                    if (plane.GetDistanceToPoint(origin) < 0f &&
                        plane.GetDistanceToPoint(c0) < 0f &&
                        plane.GetDistanceToPoint(c1) < 0f &&
                        plane.GetDistanceToPoint(c2) < 0f &&
                        plane.GetDistanceToPoint(c3) < 0f)
                    {
                        culled = true;
                        break;
                    }
                }
                if (culled) mask &= ~bit;
            }
            return mask;
        }

        // Nyquist screen-footprint cubemap sizing with hysteresis: full 1024/2048 for large or zoomed-in
        // lights, while avoiding 2048x2048x6 oversampling on small distant lights spanning a few hundred pixels.
        public static int SelectShadowResolution(LightEntry light, Camera camera, Vector4 viewportRect,
            int maxResolution, int currentResolution, bool allowDowngrade)
        {
            if (maxResolution <= 256 || camera == null) return Mathf.Max(256, maxResolution);

            bool fullViewport = (viewportRect.x <= 0.002f && viewportRect.z >= 0.998f) ||
                                (viewportRect.y <= 0.002f && viewportRect.w >= 0.998f);
            if (fullViewport) return maxResolution;

            float spanX = (viewportRect.z - viewportRect.x) * camera.scaledPixelWidth;
            float spanY = (viewportRect.w - viewportRect.y) * camera.scaledPixelHeight;
            float rectPixels = Mathf.Max(spanX, spanY);

            float desiredTexels;
            if (light.Kind == LightKind.Spot)
            {
                float halfTan = Mathf.Clamp(Mathf.Tan(light.Angle * 0.5f * Mathf.Deg2Rad), 0.25f, 1.2f);
                desiredTexels = rectPixels * 0.95f / halfTan;
            }
            else
            {
                desiredTexels = rectPixels * 0.85f;
            }

            int floorRes = rectPixels >= 180f ? Mathf.Min(512, maxResolution) : 256;
            if (currentResolution > 0 && currentResolution <= maxResolution)
            {
                if (desiredTexels > currentResolution * 1.12f)
                    return Mathf.Min(maxResolution, NextPowerOfTwo(Mathf.CeilToInt(desiredTexels)));
                if (allowDowngrade && desiredTexels < currentResolution * 0.42f)
                    return Mathf.Clamp(NextPowerOfTwo(Mathf.CeilToInt(desiredTexels)), floorRes, maxResolution);
                return Mathf.Max(floorRes, currentResolution);
            }

            return Mathf.Clamp(NextPowerOfTwo(Mathf.CeilToInt(desiredTexels)), floorRes, maxResolution);
        }

        private static int NextPowerOfTwo(int value)
        {
            if (value <= 256) return 256;
            if (value <= 512) return 512;
            if (value <= 1024) return 1024;
            return 2048;
        }

        public static bool TryViewportBounds(Matrix4x4 view, Matrix4x4 proj, Matrix4x4 viewProj, float near,
            bool orthographic, Bounds bounds, bool pointLight, out Vector4 rect)
        {
            // A diagonal spotlight can have a cubic bounding box too. Only point
            // lights are contained by the inscribed sphere of that box.
            Vector4 sphereRect = new Vector4(0f, 0f, 1f, 1f);
            if (!orthographic)
            {
                float radius = pointLight ? bounds.extents.x : bounds.extents.magnitude;
                if (!TrySphereViewportRect(view, proj, near, bounds.center, radius, out sphereRect))
                {
                    rect = default;
                    return false;
                }
                // For point lights (cubic bounds), the analytical sphere projection is strictly tighter than
                // projecting all 8 corners of the sqrt(3)-larger AABB — return immediately with 0 corner math.
                if (pointLight)
                {
                    rect = sphereRect;
                    return rect.z > rect.x && rect.w > rect.y;
                }
            }

            Vector3 c = bounds.center;
            Vector3 e = bounds.extents;
            float minX = 1f, minY = 1f, maxX = 0f, maxY = 0f;
            for (int corner = 0; corner < 8; ++corner)
            {
                float px = c.x + ((corner & 1) == 0 ? -e.x : e.x);
                float py = c.y + ((corner & 2) == 0 ? -e.y : e.y);
                float pz = c.z + ((corner & 4) == 0 ? -e.z : e.z);
                float vz = -(view.m20 * px + view.m21 * py + view.m22 * pz + view.m23);
                if (vz <= near)
                {
                    rect = sphereRect;
                    return rect.z > rect.x && rect.w > rect.y;
                }
                float cw = viewProj.m30 * px + viewProj.m31 * py + viewProj.m32 * pz + viewProj.m33;
                if (Mathf.Abs(cw) < 1e-6f)
                {
                    rect = sphereRect;
                    return rect.z > rect.x && rect.w > rect.y;
                }
                float invW = 0.5f / cw;
                float u = (viewProj.m00 * px + viewProj.m01 * py + viewProj.m02 * pz + viewProj.m03) * invW + 0.5f;
                float v = (viewProj.m10 * px + viewProj.m11 * py + viewProj.m12 * pz + viewProj.m13) * invW + 0.5f;
                if (u < minX) minX = u;
                if (v < minY) minY = v;
                if (u > maxX) maxX = u;
                if (v > maxY) maxY = v;
            }

            rect = new Vector4(
                Mathf.Max(sphereRect.x, Mathf.Clamp01(minX)),
                Mathf.Max(sphereRect.y, Mathf.Clamp01(minY)),
                Mathf.Min(sphereRect.z, Mathf.Clamp01(maxX)),
                Mathf.Min(sphereRect.w, Mathf.Clamp01(maxY)));
            return rect.z > rect.x && rect.w > rect.y;
        }

        private static bool TrySphereViewportRect(Matrix4x4 view, Matrix4x4 proj, float near,
            Vector3 worldCenter, float radius, out Vector4 rect)
        {
            Vector3 c = view.MultiplyPoint3x4(worldCenter);
            float cz = -c.z;
            if (cz + radius <= near)
            {
                rect = default;
                return false;
            }
            float limit = radius + near;
            if (c.x * c.x + c.y * c.y + cz * cz <= limit * limit)
            {
                rect = new Vector4(0f, 0f, 1f, 1f);
                return true;
            }

            ProjectSphereAxis(c.x, cz, radius, near, proj.m00, -proj.m02, out float minX, out float maxX);
            ProjectSphereAxis(c.y, cz, radius, near, proj.m11, -proj.m12, out float minY, out float maxY);
            const float pad = 0.004f;
            rect = new Vector4(
                Mathf.Clamp01(minX - pad),
                Mathf.Clamp01(minY - pad),
                Mathf.Clamp01(maxX + pad),
                Mathf.Clamp01(maxY + pad));
            return rect.z > rect.x && rect.w > rect.y;
        }

        private static void ProjectSphereAxis(float ca, float cz, float r, float near, float scale, float offset,
            out float minUv, out float maxUv)
        {
            float d2 = ca * ca + cz * cz;
            float r2 = r * r;
            if (d2 <= r2)
            {
                minUv = 0f;
                maxUv = 1f;
                return;
            }
            float invLen = 1f / Mathf.Sqrt(d2);
            float sinA = r * invLen;
            float cosA = Mathf.Sqrt(d2 - r2) * invLen;

            float tMinA = ca * cosA - cz * sinA;
            float tMinZ = cz * cosA + ca * sinA;
            minUv = tMinZ <= near ? 0f : ((scale * tMinA) / tMinZ + offset) * 0.5f + 0.5f;

            float tMaxA = ca * cosA + cz * sinA;
            float tMaxZ = cz * cosA - ca * sinA;
            maxUv = tMaxZ <= near ? 1f : ((scale * tMaxA) / tMaxZ + offset) * 0.5f + 0.5f;
        }
    }
}
