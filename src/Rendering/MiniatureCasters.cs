using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace TSDynamicLights.Rendering
{
    internal sealed class MiniatureCasters : IDisposable
    {
        private sealed class Caster
        {
            public Transform Root;
            public readonly List<Renderer> Renderers = new List<Renderer>();
            public readonly Dictionary<SkinnedMeshRenderer, Mesh> Baked = new Dictionary<SkinnedMeshRenderer, Mesh>();
            public Matrix4x4 Pose;
            public Bounds Bounds;
            public bool HasBounds;
            public int ChildCount;
            public float NextRendererScan;
            public float NextAnimationUpdate;
            public int LastSeen;
        }

        private readonly Dictionary<CreatureBoardAsset, Caster> _casters = new Dictionary<CreatureBoardAsset, Caster>();
        private readonly List<CreatureBoardAsset> _removed = new List<CreatureBoardAsset>();
        private int _scan;

        public bool Any => _casters.Count != 0;

        public void Update(Action<Bounds> invalidate, float now)
        {
            ++_scan;
            if (CreaturePresenter.HasInstance)
            {
                foreach (var asset in CreaturePresenter.GetTempReadOnlyViewOfAllCreatureAssets())
                {
                    if (asset == null || !asset.IsVisible || asset.IsExplicitlyHidden ||
                        !asset.TryGetActiveMorph(out CreatureMorph morph) || morph == null || !morph.HasLoaded)
                        continue;

                    Transform root = morph.VisualRootTransform;
                    if (root != null) Track(asset, root, invalidate, now);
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

        private void Track(CreatureBoardAsset asset, Transform root, Action<Bounds> invalidate, float now)
        {
            if (!_casters.TryGetValue(asset, out Caster caster))
            {
                caster = new Caster();
                _casters.Add(asset, caster);
            }
            caster.LastSeen = _scan;
            int childCount = root.childCount;
            bool refresh = caster.Root != root || childCount != caster.ChildCount ||
                (!caster.HasBounds && now >= caster.NextRendererScan);
            if (refresh)
            {
                ReleaseMeshes(caster);
                caster.Root = root;
                caster.ChildCount = childCount;
                root.GetComponentsInChildren(true, caster.Renderers);
                // A loaded asset can publish its nested renderers after the first scan.
                caster.NextRendererScan = now + 0.25f;
            }

            Bounds bounds = default;
            bool hasBounds = false;
            bool skinned = false;
            foreach (var renderer in caster.Renderers)
            {
                if (!Renderable(renderer)) continue;
                Bounds rendererBounds = renderer.bounds;
                if (rendererBounds.extents.sqrMagnitude < 0.0000001f) continue;
                if (hasBounds) bounds.Encapsulate(rendererBounds);
                else { bounds = rendererBounds; hasBounds = true; }
                skinned |= renderer is SkinnedMeshRenderer;
            }

            Matrix4x4 pose = root.localToWorldMatrix;
            bool changed = refresh || hasBounds != caster.HasBounds || !Near(pose, caster.Pose) ||
                (bounds.center - caster.Bounds.center).sqrMagnitude > 0.000025f ||
                (bounds.extents - caster.Bounds.extents).sqrMagnitude > 0.000025f;
            bool animated = skinned && now >= caster.NextAnimationUpdate;
            if (changed || animated)
            {
                if (caster.HasBounds && changed) invalidate(caster.Bounds);
                if (hasBounds) invalidate(bounds);
                caster.Pose = pose;
                caster.Bounds = bounds;
                caster.HasBounds = hasBounds;
                if (skinned) caster.NextAnimationUpdate = now + 0.1f;
            }
        }

        public void Record(CommandBuffer commands, LightEntry light, Material material)
        {
            Bounds influence = LightVolume.Bounds(light);
            Vector3 position = light.Position;
            float rangeSq = light.Range * light.Range;
            foreach (var caster in _casters.Values)
            {
                if (!caster.HasBounds || !influence.Intersects(caster.Bounds) ||
                    caster.Bounds.SqrDistance(position) > rangeSq)
                    continue;

                foreach (var renderer in caster.Renderers)
                {
                    if (!Renderable(renderer)) continue;
                    Mesh mesh;
                    if (renderer is SkinnedMeshRenderer skin)
                    {
                        if (!caster.Baked.TryGetValue(skin, out mesh))
                        {
                            mesh = new Mesh { name = "Dynamic Lights miniature shadow", hideFlags = HideFlags.HideAndDontSave };
                            mesh.MarkDynamic();
                            caster.Baked.Add(skin, mesh);
                        }
                        skin.BakeMesh(mesh);
                    }
                    else
                    {
                        var filter = renderer.GetComponent<MeshFilter>();
                        mesh = filter != null ? filter.sharedMesh : null;
                    }

                    if (mesh == null) continue;
                    for (int submesh = 0; submesh < mesh.subMeshCount; ++submesh)
                        commands.DrawMesh(mesh, renderer.localToWorldMatrix, material, submesh, 2);
                }
            }
        }

        public void RecordReceivers(CommandBuffer commands, Plane[] planes, Material material)
        {
            foreach (var caster in _casters.Values)
            {
                if (!caster.HasBounds || !GeometryUtility.TestPlanesAABB(planes, caster.Bounds)) continue;
                foreach (var renderer in caster.Renderers)
                {
                    if (!Renderable(renderer)) continue;
                    Mesh mesh = renderer is SkinnedMeshRenderer skin ? skin.sharedMesh :
                        renderer.GetComponent<MeshFilter>()?.sharedMesh;
                    if (mesh == null) continue;
                    for (int submesh = 0; submesh < mesh.subMeshCount; ++submesh)
                        commands.DrawRenderer(renderer, material, submesh, 3);
                }
            }
        }

        private static bool Renderable(Renderer renderer) =>
            renderer != null && renderer.enabled && !renderer.forceRenderingOff && renderer.gameObject.activeInHierarchy &&
            (renderer is MeshRenderer || (renderer is SkinnedMeshRenderer skin && skin.sharedMesh != null));

        private static bool Near(Matrix4x4 left, Matrix4x4 right)
        {
            for (int column = 0; column < 4; ++column)
                if ((left.GetColumn(column) - right.GetColumn(column)).sqrMagnitude > 0.000025f)
                    return false;
            return true;
        }

        private static void ReleaseMeshes(Caster caster)
        {
            foreach (var mesh in caster.Baked.Values) Object.Destroy(mesh);
            caster.Baked.Clear();
            caster.Renderers.Clear();
        }

        public void Dispose()
        {
            foreach (var caster in _casters.Values) ReleaseMeshes(caster);
            _casters.Clear();
            _removed.Clear();
        }
    }
}
