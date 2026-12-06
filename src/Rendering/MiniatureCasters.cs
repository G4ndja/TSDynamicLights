using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace TSDynamicLights.Rendering
{
    internal sealed class MiniatureCasters : IDisposable
    {
        internal readonly struct LightCoverage
        {
            private readonly Bounds _bounds;
            private readonly Vector3 _origin;
            private readonly float _rangeSquared;

            public LightCoverage(LightEntry light)
            {
                _origin = light.Position;
                _bounds = LightVolume.Bounds(light, _origin);
                float motion = light.IsTorch ? TorchFlicker.MotionRadius : 0f;
                _bounds.Expand(2f * motion);
                float range = light.Range + motion;
                _rangeSquared = range * range;
            }

            public bool Intersects(Bounds bounds) =>
                _bounds.Intersects(bounds) && bounds.SqrDistance(_origin) <= _rangeSquared;
        }

        private sealed class SkinPose
        {
            private readonly Transform[] _bones;
            private readonly Matrix4x4[] _matrices;
            private readonly float[] _weights;

            public SkinPose(SkinnedMeshRenderer skin)
            {
                _bones = skin.bones;
                _matrices = new Matrix4x4[_bones.Length];
                _weights = new float[skin.sharedMesh.blendShapeCount];
            }

            public bool Sample(SkinnedMeshRenderer skin)
            {
                bool changed = false;
                for (int i = 0; i < _bones.Length; ++i)
                {
                    Matrix4x4 pose = _bones[i] != null ? _bones[i].localToWorldMatrix : default;
                    if (Near(pose, _matrices[i])) continue;
                    _matrices[i] = pose;
                    changed = true;
                }
                for (int i = 0; i < _weights.Length; ++i)
                {
                    float weight = skin.GetBlendShapeWeight(i);
                    if (Mathf.Abs(weight - _weights[i]) < 0.001f) continue;
                    _weights[i] = weight;
                    changed = true;
                }
                return changed;
            }
        }

        private sealed class Caster : IGmOverlayRendererVisitor
        {
            public CreatureMorph Morph;
            public readonly List<Renderer> Renderers = new List<Renderer>();
            public readonly List<(Renderer Renderer, Bounds Bounds)> Samples =
                new List<(Renderer, Bounds)>();
            public readonly List<(Renderer Renderer, Matrix4x4 Matrix)> Poses =
                new List<(Renderer, Matrix4x4)>();
            public readonly Dictionary<SkinnedMeshRenderer, (Mesh Mesh, SkinPose Pose)> Skins =
                new Dictionary<SkinnedMeshRenderer, (Mesh, SkinPose)>();
            public readonly Dictionary<SkinnedMeshRenderer, (Mesh Mesh, int Frame)> Baked =
                new Dictionary<SkinnedMeshRenderer, (Mesh, int)>();
            public readonly Dictionary<Renderer, MeshFilter> MeshFilters =
                new Dictionary<Renderer, MeshFilter>();
            public Bounds Bounds;
            public bool HasBounds;
            public Bounds VisualBounds;
            public bool HasVisualBounds;
            public double NextAnimationUpdate;
            public int LastSeen;

            public void Visit(Renderer renderer) => Renderers.Add(renderer);
        }

        private readonly Dictionary<CreatureBoardAsset, Caster> _casters = new Dictionary<CreatureBoardAsset, Caster>();
        private readonly List<CreatureBoardAsset> _removed = new List<CreatureBoardAsset>();
        private readonly List<LightCoverage> _captureLights = new List<LightCoverage>();
        private readonly List<(Renderer Renderer, int Submeshes)> _receivers = new List<(Renderer, int)>();
        private int _scan;

        public void Update(IReadOnlyList<LightEntry> lights, Action<Bounds> invalidate, double now, double animationInterval)
        {
            _captureLights.Clear();
            foreach (var light in lights)
                if (light.Enabled && light.Shadows != ShadowMode.Off)
                    _captureLights.Add(new LightCoverage(light));

            ++_scan;
            if (CreaturePresenter.HasInstance)
            {
                foreach (var asset in CreaturePresenter.GetTempReadOnlyViewOfAllCreatureAssets())
                {
                    if (asset == null || !asset.IsVisible || asset.IsExplicitlyHidden ||
                        !asset.TryGetActiveMorph(out CreatureMorph morph) || morph == null || !morph.HasLoaded)
                        continue;

                    Track(asset, morph, invalidate, now, animationInterval);
                }
            }

            _removed.Clear();
            foreach (var pair in _casters)
            {
                Caster caster = pair.Value;
                if (caster.LastSeen == _scan) continue;
                if (caster.HasBounds) invalidate(caster.Bounds);
                ReleaseMeshes(caster);
                _removed.Add(pair.Key);
            }
            foreach (var asset in _removed) _casters.Remove(asset);
        }

        private void Track(CreatureBoardAsset asset, CreatureMorph morph, Action<Bounds> invalidate, double now,
            double animationInterval)
        {
            if (!_casters.TryGetValue(asset, out Caster caster))
            {
                // Broad-phase reject distant unseen creatures before allocating a Caster or visiting renderers.
                if (_captureLights.Count == 0 || !RoughlyNearAnyLight(asset, _captureLights))
                    return;
                caster = new Caster();
                _casters.Add(asset, caster);
            }
            caster.LastSeen = _scan;
            if (_captureLights.Count == 0 || !RoughlyNearAnyLight(asset, _captureLights))
            {
                caster.HasVisualBounds = false;
                if (caster.HasBounds)
                {
                    invalidate(caster.Bounds);
                    caster.HasBounds = false;
                    caster.Poses.Clear();
                    caster.Samples.Clear();
                    caster.NextAnimationUpdate = now;
                }
                return;
            }
            bool changed = caster.Morph != morph;
            if (changed)
            {
                ReleaseMeshes(caster);
                caster.Morph = morph;
                caster.NextAnimationUpdate = now;
            }
            caster.Renderers.Clear();
            caster.Samples.Clear();
            asset.VisitActiveHighlightableRenderers(caster);

            caster.HasVisualBounds = false;
            foreach (var renderer in caster.Renderers)
            {
                if (!Renderable(renderer))
                    continue;
                // This uses the game's registered renderers, including the base and any animated
                // geometry that protrudes beyond the creature's nominal dimensions.
                Bounds rendererBounds = renderer.bounds;
                caster.Samples.Add((renderer, rendererBounds));
                if (caster.HasVisualBounds) caster.VisualBounds.Encapsulate(rendererBounds);
                else { caster.VisualBounds = rendererBounds; caster.HasVisualBounds = true; }
            }

            if (!caster.HasVisualBounds || !IntersectsLight(caster.VisualBounds, _captureLights))
            {
                if (caster.HasBounds)
                {
                    invalidate(caster.Bounds);
                    caster.HasBounds = false;
                    caster.Poses.Clear();
                    caster.NextAnimationUpdate = now;
                }
                return;
            }

            Bounds bounds = default;
            bool hasBounds = false;
            bool sampleAnimation = now >= caster.NextAnimationUpdate;
            int count = 0;
            foreach (var (renderer, rendererBounds) in caster.Samples)
            {
                if (!Casts(renderer)) continue;
                if (rendererBounds.extents.sqrMagnitude < 0.0000001f) continue;
                Matrix4x4 pose = renderer.localToWorldMatrix;
                if (count == caster.Poses.Count)
                {
                    caster.Poses.Add((renderer, pose));
                    changed = true;
                }
                else if (caster.Poses[count].Renderer != renderer || !Near(pose, caster.Poses[count].Matrix))
                {
                    caster.Poses[count] = (renderer, pose);
                    changed = true;
                }
                ++count;
                if (hasBounds) bounds.Encapsulate(rendererBounds);
                else { bounds = rendererBounds; hasBounds = true; }
                if (sampleAnimation && renderer is SkinnedMeshRenderer skin)
                {
                    if (!caster.Skins.TryGetValue(skin, out var tracked) || tracked.Mesh != skin.sharedMesh)
                    {
                        tracked = (skin.sharedMesh, new SkinPose(skin));
                        caster.Skins[skin] = tracked;
                        changed = true;
                    }
                    changed |= tracked.Pose.Sample(skin);
                }
            }

            if (count < caster.Poses.Count)
            {
                caster.Poses.RemoveRange(count, caster.Poses.Count - count);
                changed = true;
            }
            changed |= hasBounds != caster.HasBounds ||
                (bounds.center - caster.Bounds.center).sqrMagnitude > 0.000025f ||
                (bounds.extents - caster.Bounds.extents).sqrMagnitude > 0.000025f;
            if (sampleAnimation)
                caster.NextAnimationUpdate = now - caster.NextAnimationUpdate < animationInterval
                    ? caster.NextAnimationUpdate + animationInterval : now + animationInterval;

            if (changed)
            {
                if (caster.HasBounds) invalidate(caster.Bounds);
                if (hasBounds) invalidate(bounds);
                caster.Bounds = bounds;
                caster.HasBounds = hasBounds;
            }
        }

        public const int PassMiniatureDepth = 1;
        public const int PassMiniatureReceiver = 2;

        public int Record(CommandBuffer[] faces, LightEntry light, Vector3 position, int faceMask, Material material)
        {
            if (faceMask == 0 || material == null) return 0;
            int populatedFaces = 0;
            Bounds influence = LightVolume.Bounds(light, position);
            float rangeSq = light.Range * light.Range;
            foreach (var caster in _casters.Values)
            {
                if (!caster.HasBounds || !influence.Intersects(caster.Bounds) ||
                    caster.Bounds.SqrDistance(position) > rangeSq)
                    continue;

                foreach (var (renderer, bounds) in caster.Samples)
                {
                    int visibleFaces = CubemapFaceCommands.IntersectingFaces(bounds, position, faceMask);
                    if (visibleFaces == 0) continue;
                    if (!Casts(renderer)) continue;
                    Mesh mesh;
                    if (renderer is SkinnedMeshRenderer skin)
                    {
                        if (!caster.Baked.TryGetValue(skin, out var baked))
                        {
                            mesh = new Mesh { name = "Dynamic Lights miniature shadow", hideFlags = HideFlags.HideAndDontSave };
                            mesh.MarkDynamic();
                            baked = (mesh, -1);
                        }
                        mesh = baked.Mesh;
                        if (baked.Frame != Time.frameCount)
                        {
                            // Bake with useScale: true so vertices stay in local space and do not
                            // double-apply lossyScale when drawn with renderer.localToWorldMatrix.
                            skin.BakeMesh(mesh, true);
                            caster.Baked[skin] = (mesh, Time.frameCount);
                        }
                    }
                    else
                    {
                        mesh = GetStaticSharedMesh(caster, renderer);
                    }

                    if (mesh == null) continue;
                    int count = mesh.subMeshCount;
                    if (count <= 0) continue;
                    Matrix4x4 pose = renderer.localToWorldMatrix;
                    populatedFaces |= visibleFaces;
                    for (int face = 0; face < faces.Length; ++face)
                    {
                        if ((visibleFaces & (1 << face)) == 0) continue;
                        for (int submesh = 0; submesh < count; ++submesh)
                            faces[face].DrawMesh(mesh, pose, material, submesh, PassMiniatureDepth);
                    }
                }
            }
            return populatedFaces;
        }

        public bool CollectReceivers(Plane[] planes, IReadOnlyList<LightCoverage> lights)
        {
            _receivers.Clear();
            if (lights.Count == 0) return false;
            foreach (var caster in _casters.Values)
            {
                if (!caster.HasVisualBounds || !GeometryUtility.TestPlanesAABB(planes, caster.VisualBounds) ||
                    !IntersectsLight(caster.VisualBounds, lights))
                    continue;
                foreach (var (renderer, bounds) in caster.Samples)
                {
                    if (!GeometryUtility.TestPlanesAABB(planes, bounds) || !IntersectsLight(bounds, lights)) continue;
                    if (!Renderable(renderer)) continue;
                    Mesh mesh = renderer is SkinnedMeshRenderer skin ? skin.sharedMesh :
                        GetStaticSharedMesh(caster, renderer);
                    if (mesh != null && mesh.subMeshCount > 0)
                        _receivers.Add((renderer, mesh.subMeshCount));
                }
            }
            return _receivers.Count != 0;
        }

        private static Mesh GetStaticSharedMesh(Caster caster, Renderer renderer)
        {
            if (!caster.MeshFilters.TryGetValue(renderer, out MeshFilter filter))
            {
                filter = renderer.GetComponent<MeshFilter>();
                caster.MeshFilters[renderer] = filter;
            }
            return filter != null ? filter.sharedMesh : null;
        }

        private static bool RoughlyNearAnyLight(CreatureBoardAsset asset, IReadOnlyList<LightCoverage> lights)
        {
            float scale = 1f;
            try { scale = Mathf.Max(1f, asset.Scale); } catch { }
            float radius = Mathf.Max(3.5f, scale * 3.5f);
            Vector3 pos = asset.transform.position;
            var broad = new Bounds(new Vector3(pos.x, pos.y + scale * 1.25f, pos.z),
                new Vector3(radius * 2f, radius * 2f, radius * 2f));
            return IntersectsLight(broad, lights);
        }

        public void RecordReceivers(CommandBuffer commands, Material material)
        {
            foreach (var (renderer, submeshes) in _receivers)
                for (int submesh = 0; submesh < submeshes; ++submesh)
                    commands.DrawRenderer(renderer, material, submesh, PassMiniatureReceiver);
        }

        private static bool IntersectsLight(Bounds bounds, IReadOnlyList<LightCoverage> lights)
        {
            for (int i = 0; i < lights.Count; ++i)
                if (lights[i].Intersects(bounds)) return true;
            return false;
        }

        private static bool Renderable(Renderer renderer) =>
            renderer != null && renderer.enabled && !renderer.forceRenderingOff && renderer.gameObject.activeInHierarchy &&
            (renderer is MeshRenderer || (renderer is SkinnedMeshRenderer skin && skin.sharedMesh != null));

        private static bool Casts(Renderer renderer) => Renderable(renderer) &&
            renderer.shadowCastingMode != ShadowCastingMode.Off;

        private static bool Near(Matrix4x4 left, Matrix4x4 right)
        {
            for (int column = 0; column < 4; ++column)
                if ((left.GetColumn(column) - right.GetColumn(column)).sqrMagnitude > 0.00000025f)
                    return false;
            return true;
        }

        private static void ReleaseMeshes(Caster caster)
        {
            foreach (var baked in caster.Baked.Values) Object.Destroy(baked.Mesh);
            caster.Baked.Clear();
            caster.Skins.Clear();
            caster.MeshFilters.Clear();
            caster.Renderers.Clear();
            caster.Samples.Clear();
        }

        public void Dispose()
        {
            foreach (var caster in _casters.Values) ReleaseMeshes(caster);
            _casters.Clear();
            _removed.Clear();
            _captureLights.Clear();
            _receivers.Clear();
        }
    }
}
