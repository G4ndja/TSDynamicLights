using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace TSDynamicLights.Rendering
{
    internal sealed class ShadowCache : IDisposable
    {
        private sealed class Slot
        {
            public LightEntry Owner;
            public RenderTexture Cube;
            public Vector3 Position;
            public Vector3 Direction;
            public float Range;
            public float Angle;
            public LightKind Kind;
            public bool Dirty;
            public bool Ready;

            public bool Matches(LightEntry light) => Position == light.Position && Range == light.Range &&
                Kind == light.Kind && (Kind == LightKind.Point || (Direction == light.Direction && Angle == light.Angle));

            public void CaptureState(LightEntry light)
            {
                Position = light.Position;
                Range = light.Range;
                Direction = light.Direction;
                Angle = light.Angle;
                Kind = light.Kind;
                Dirty = false;
                Ready = true;
            }
        }

        private readonly Slot[] _slots;
        private readonly int _resolution;
        private readonly ManualLogSource _log;
        private BoardPresentation _board;
        private BoardOccluderCapture _capture;
        private Camera _camera;
        private GameObject _cameraObject;
        private Material _occluder, _floorMaterial;
        private Mesh _floor;
        private bool _failed;

        public int Capacity => _slots.Length;
        public int Resolution => _resolution;
        public bool Available => !_failed;

        public ShadowCache(int capacity, int resolution, ManualLogSource log)
        {
            _resolution = resolution;
            _log = log;
            _slots = new Slot[capacity];
            for (int i = 0; i < _slots.Length; ++i) _slots[i] = new Slot();
        }

        public void UseBoard(BoardPresentation board)
        {
            if (ReferenceEquals(_board, board)) return;
            if (_board != null) _board.OnZoneHasPresented -= ZoneChanged;
            _capture?.Dispose();
            _capture = null;
            _board = board;
            _failed = false;
            foreach (var slot in _slots)
            {
                slot.Owner = null;
                slot.Ready = false;
            }
            if (_board != null) _board.OnZoneHasPresented += ZoneChanged;
        }

        public void Update(IReadOnlyList<LightEntry> selected)
        {
            if (_board == null || _failed) return;
            foreach (var slot in _slots)
            {
                if (slot.Owner == null || Contains(selected, slot.Owner)) continue;
                slot.Owner = null;
                slot.Ready = false;
            }

            // Bind all selected lights, then refresh only the highest priority dirty map.
            Slot next = null;
            foreach (var light in selected)
            {
                Slot slot = Find(light);
                if (slot == null)
                {
                    foreach (var candidate in _slots)
                    {
                        if (candidate.Owner != null) continue;
                        candidate.Owner = light;
                        candidate.Ready = false;
                        slot = candidate;
                        break;
                    }
                }
                if (slot != null && (slot.Dirty || !slot.Ready || !slot.Matches(light)) && next == null)
                    next = slot;
            }
            if (next == null) return;

            try
            {
                EnsureResources();
                next.Cube ??= CreateCube();
                var light = next.Owner;
                _camera.farClipPlane = light.Range;
                _camera.backgroundColor = new Color(3f * light.Range * light.Range + 1f, 0f, 0f, 0f);
                if (_capture.UsesCamera)
                {
                    float distance = QualitySettings.shadowDistance;
                    try
                    {
                        SharedBatchRenderer.SetBatchShadowRenderingState(false);
                        QualitySettings.shadowDistance = 0f;
                        Render();
                    }
                    finally
                    {
                        QualitySettings.shadowDistance = distance;
                        SharedBatchRenderer.SetBatchShadowRenderingState(true);
                    }
                }
                else
                    Render();

                next.CaptureState(light);
                void Render() => _capture.Capture(_board, _camera, light, next.Cube, _occluder, _floor, _floorMaterial);
            }
            catch (Exception ex)
            {
                _failed = true;
                _log.LogWarning($"Dynamic Lights disabled shadow captures for this board: {ex}");
            }
        }

        public bool HasMap(LightEntry light) => Find(light)?.Ready == true;
        public RenderTexture Map(LightEntry light)
        {
            if (_failed) return null;
            var slot = Find(light);
            return slot != null && slot.Ready && slot.Matches(light) ? slot.Cube : null;
        }

        private Slot Find(LightEntry light)
        {
            foreach (var slot in _slots)
                if (ReferenceEquals(light, slot.Owner)) return slot;
            return null;
        }

        private static bool Contains(IReadOnlyList<LightEntry> lights, LightEntry light)
        {
            foreach (var item in lights)
                if (ReferenceEquals(item, light)) return true;
            return false;
        }

        private void ZoneChanged(ZonePresentation zone)
        {
            Bounds bounds = zone.ZoneBoundsWithOverlap;
            foreach (var slot in _slots)
                if (slot.Owner != null && bounds.Intersects(LightVolume.Bounds(slot.Owner)))
                    slot.Dirty = true;
        }

        private void EnsureResources()
        {
            if (_camera == null)
            {
                var manager = ViewPointManager.Instance;
                _occluder = new Material(manager.TilePropOccluderShader) { enableInstancing = true };
                _floorMaterial = new Material(manager.StandardOccluderShader);
                _cameraObject = new GameObject("Dynamic Lights shadow camera") { hideFlags = HideFlags.HideAndDontSave };
                _cameraObject.SetActive(false);
                _camera = _cameraObject.AddComponent<Camera>();
                _camera.enabled = false;
                _camera.aspect = 1f;
                _camera.fieldOfView = 90f;
                _camera.nearClipPlane = 0.035f;
                _camera.cullingMask = 1 << 7;
                _camera.clearFlags = CameraClearFlags.SolidColor;
                _camera.renderingPath = RenderingPath.Forward;
                _camera.allowMSAA = false;
                _camera.allowHDR = true;

                var primitive = GameObject.CreatePrimitive(PrimitiveType.Cube);
                primitive.SetActive(false);
                _floor = primitive.GetComponent<MeshFilter>().sharedMesh;
                Object.Destroy(primitive);
            }

            _capture ??= new BoardOccluderCapture(_board, CameraController.Instance.CullingComputeShader);
        }

        private RenderTexture CreateCube()
        {
            var format = SystemInfo.IsFormatSupported(GraphicsFormat.R32_SFloat, FormatUsage.Render) &&
                SystemInfo.IsFormatSupported(GraphicsFormat.R32_SFloat, FormatUsage.Sample)
                ? GraphicsFormat.R32_SFloat : GraphicsFormat.R32G32_SFloat;
            var cube = new RenderTexture(_resolution, _resolution, 24, format, 0)
            {
                name = "Dynamic Lights shadow map",
                dimension = TextureDimension.Cube,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
                autoGenerateMips = false
            };
            if (cube.Create()) return cube;
            Object.Destroy(cube);
            throw new InvalidOperationException("Could not allocate a shadow cubemap.");
        }

        public void Dispose()
        {
            UseBoard(null);
            foreach (var slot in _slots)
                if (slot.Cube != null) { slot.Cube.Release(); Object.Destroy(slot.Cube); }
            if (_cameraObject != null) Object.Destroy(_cameraObject);
            if (_occluder != null) Object.Destroy(_occluder);
            if (_floorMaterial != null) Object.Destroy(_floorMaterial);
        }
    }
}
