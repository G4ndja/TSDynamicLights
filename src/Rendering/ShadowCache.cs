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
            public bool MiniatureDirty;
            public bool Ready;
            public int LastUsedFrame;
            public int LastCaptureFrame;
            public float NextMiniatureCapture;

            public bool Matches(LightEntry light) => Position == light.Position && Range == light.Range &&
                Kind == light.Kind && (Kind == LightKind.Point || (Direction == light.Direction && Angle == light.Angle));

            public void CaptureState(LightEntry light, float now)
            {
                Position = light.Position;
                Range = light.Range;
                Direction = light.Direction;
                Angle = light.Angle;
                Kind = light.Kind;
                Dirty = false;
                MiniatureDirty = false;
                LastCaptureFrame = Time.frameCount;
                NextMiniatureCapture = now + 1f / 30f;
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
        private readonly MiniatureCasters _minis = new MiniatureCasters();
        private readonly Action<Bounds> _miniatureChanged;

        public int Capacity => _slots.Length;
        public int Resolution => _resolution;
        public bool Available => !_failed;

        public ShadowCache(int capacity, int resolution, ManualLogSource log)
        {
            _resolution = resolution;
            _log = log;
            _miniatureChanged = MiniatureChanged;
            _slots = new Slot[capacity];
            for (int i = 0; i < _slots.Length; ++i) _slots[i] = new Slot();
        }

        public void UseBoard(BoardPresentation board)
        {
            if (ReferenceEquals(_board, board)) return;
            if (_board != null) _board.OnZoneHasPresented -= ZoneChanged;
            _capture?.Dispose();
            _capture = null;
            _minis.Dispose();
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
            if (_board == null || _failed || selected.Count == 0 ||
                !CameraController.HasInstance || !ViewPointManager.HasInstance) return;

            float now = Time.unscaledTime;
            _minis.Update(_miniatureChanged, now);
            Slot next = null;
            foreach (var light in selected)
            {
                if (!light.Enabled || light.Shadows == ShadowMode.Off) continue;
                Slot slot = Find(light) ?? Assign(light, selected);
                if (slot == null) continue;
                slot.LastUsedFrame = Time.frameCount;
                bool invalid = !slot.Ready || !slot.Matches(light);
                if (!invalid && !slot.Dirty && !(slot.MiniatureDirty && now >= slot.NextMiniatureCapture))
                    continue;
                if (next == null || slot.LastCaptureFrame < next.LastCaptureFrame)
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

                next.CaptureState(light, now);
                void Render() => _capture.Capture(_board, _camera, light, next.Cube, _occluder, _floor, _floorMaterial, _minis);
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

        private Slot Assign(LightEntry light, IReadOnlyList<LightEntry> selected)
        {
            Slot candidate = null;
            foreach (var slot in _slots)
            {
                if (slot.Owner == null) { candidate = slot; break; }
                if (Contains(selected, slot.Owner)) continue;
                if (candidate == null || slot.LastUsedFrame < candidate.LastUsedFrame)
                    candidate = slot;
            }
            if (candidate == null) return null;
            candidate.Owner = light;
            candidate.Ready = false;
            candidate.LastCaptureFrame = -1;
            return candidate;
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

        private void MiniatureChanged(Bounds bounds)
        {
            foreach (var slot in _slots)
                if (slot.Owner != null && bounds.Intersects(LightVolume.Bounds(slot.Owner)))
                    slot.MiniatureDirty = true;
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
