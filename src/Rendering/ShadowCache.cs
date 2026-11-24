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
        private const float IdleSeconds = 5f;
        private const float AllocationRetrySeconds = 5f;
        private const double DefaultRefreshInterval = 1.0 / 30;

        private sealed class Slot
        {
            public LightEntry Owner;
            public RenderTexture Cube;
            public Vector3 Position;
            public Vector3 CaptureOrigin;
            public Vector3 Direction;
            public float Range;
            public float Angle;
            public LightKind Kind;
            public Bounds Influence;
            public bool Dirty;
            public bool MiniatureDirty;
            public bool Ready;
            public bool Torch;
            public double LastUsed;
            public int LastCaptureFrame = -1;
            public double NextMiniatureCapture;
            public double NextTorchCapture;
            public double RetryAfter;

            public bool Matches(LightEntry light) => Position == light.Position && Range == light.Range &&
                Torch == light.IsTorch && Kind == light.Kind &&
                (Kind == LightKind.Point || (Direction == light.Direction && Angle == light.Angle));

            public void CaptureState(LightEntry light, double now, Vector3 origin, bool boardRefreshed,
                double refreshInterval)
            {
                Position = light.Position;
                CaptureOrigin = origin;
                Range = light.Range;
                Direction = light.Direction;
                Angle = light.Angle;
                Kind = light.Kind;
                Influence = LightVolume.Bounds(light, origin);
                Torch = light.IsTorch;
                Dirty = false;
                MiniatureDirty = false;
                LastCaptureFrame = Time.frameCount;
                NextMiniatureCapture = AdvanceDeadline(NextMiniatureCapture, now, refreshInterval);
                if (boardRefreshed) NextTorchCapture = AdvanceDeadline(NextTorchCapture, now, refreshInterval);
                Ready = true;
            }
        }

        private readonly Dictionary<LightEntry, Slot> _slots = new Dictionary<LightEntry, Slot>();
        private readonly List<LightEntry> _expired = new List<LightEntry>();
        private readonly int _resolution;
        private readonly ManualLogSource _log;
        private BoardPresentation _board;
        private BoardOccluderCapture _capture;
        private Camera _camera;
        private GameObject _cameraObject;
        private Material _occluder, _floorMaterial;
        private Mesh _floor;
        private bool _failed;
        private double _nextAllocationWarning;
        private double _refreshInterval = DefaultRefreshInterval;
        private readonly MiniatureCasters _minis = new MiniatureCasters();
        private readonly Action<Bounds> _miniatureChanged;

        public int Resolution => _resolution;
        public bool Available => !_failed;
        public MiniatureCasters Miniatures => _minis;

        public ShadowCache(int resolution, ManualLogSource log)
        {
            _resolution = resolution;
            _log = log;
            _miniatureChanged = MiniatureChanged;
        }

        public void SetRefreshRate(int framesPerSecond)
        {
            double interval = framesPerSecond == 60 ? 1.0 / 60 : DefaultRefreshInterval;
            if (interval == _refreshInterval) return;
            double shift = interval - _refreshInterval;
            _refreshInterval = interval;
            foreach (var slot in _slots.Values)
            {
                if (!slot.Ready) continue;
                slot.NextMiniatureCapture += shift;
                slot.NextTorchCapture += shift;
            }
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
            _nextAllocationWarning = 0f;
            ClearSlots();
            if (_board != null) _board.OnZoneHasPresented += ZoneChanged;
        }

        public void Update(IReadOnlyList<LightEntry> selected, Material miniatureMaterial)
        {
            if (_board == null) return;

            double now = Time.unscaledTimeAsDouble;
            Slot next = null;
            if (!_failed && selected.Count != 0 && CameraController.HasInstance && ViewPointManager.HasInstance)
            {
                _minis.Update(_miniatureChanged, (float)now);
                next = SelectNext(selected, now);
            }
            ReleaseIdle(now);
            if (next == null || !TryEnsureCube(next, now)) return;

            try
            {
                EnsureResources();
                var light = next.Owner;
                bool refreshBoard = !MapReady(next, light) || next.Dirty || TorchMoved(next, light, now);
                Vector3 origin = refreshBoard ? TorchOrigin(light, now) : next.CaptureOrigin;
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
                else if (!refreshBoard)
                    _capture.RefreshMiniatures(_camera, next.Cube, light, origin, _minis, miniatureMaterial);
                else
                    Render();

                next.CaptureState(light, now, origin, refreshBoard, _refreshInterval);
                void Render() => _capture.Capture(_board, _camera, light, origin, next.Cube, _occluder, _floor,
                    _floorMaterial, _minis, miniatureMaterial);
            }
            catch (Exception ex)
            {
                _failed = true;
                _log.LogWarning($"Dynamic Lights disabled shadow captures for this board: {ex}");
            }
        }

        public RenderTexture Map(LightEntry light, out Vector3 origin)
        {
            if (!_failed && _slots.TryGetValue(light, out Slot slot) && MapReady(slot, light))
            {
                origin = slot.CaptureOrigin;
                return slot.Cube;
            }
            origin = default;
            return null;
        }

        private Slot SelectNext(IReadOnlyList<LightEntry> selected, double now)
        {
            Slot next = null;
            Slot moving = null;
            foreach (var light in selected)
            {
                if (!light.Enabled || light.Shadows == ShadowMode.Off) continue;
                if (!_slots.TryGetValue(light, out Slot slot))
                {
                    slot = new Slot { Owner = light };
                    _slots.Add(light, slot);
                }
                slot.LastUsed = now;
                if (now < slot.RetryAfter) continue;
                if (!MapReady(slot, light) || slot.Dirty)
                {
                    if (next == null || slot.LastCaptureFrame < next.LastCaptureFrame) next = slot;
                }
                else if ((slot.MiniatureDirty && Due(now, slot.NextMiniatureCapture)) || TorchMoved(slot, light, now))
                {
                    if (moving == null || slot.LastCaptureFrame < moving.LastCaptureFrame) moving = slot;
                }
            }
            return next ?? moving;
        }

        private static bool Due(double now, double deadline) => now + 0.000001 >= deadline;

        private static double AdvanceDeadline(double deadline, double now, double interval)
        {
            // Preserve sub-frame lateness for the requested cadence, but skip missed ticks.
            return deadline > 0 && Due(now, deadline) && now - deadline < interval
                ? deadline + interval : now + interval;
        }

        private static Vector3 TorchOrigin(LightEntry light, double now) => light.IsTorch
            ? light.Position + TorchFlicker.Offset(light.Id, (float)now) : light.Position;

        private static bool TorchMoved(Slot slot, LightEntry light, double now) =>
            light.IsTorch && Due(now, slot.NextTorchCapture) && TorchOrigin(light, now) != slot.CaptureOrigin;

        private static bool MapReady(Slot slot, LightEntry light) =>
            slot.Ready && slot.Cube != null && slot.Cube.IsCreated() && slot.Matches(light);

        private void ReleaseIdle(double now)
        {
            _expired.Clear();
            foreach (var pair in _slots)
            {
                LightEntry light = pair.Key;
                Slot slot = pair.Value;
                if (light.Enabled && light.Shadows != ShadowMode.Off && now - slot.LastUsed < IdleSeconds) continue;
                ReleaseCube(slot);
                _expired.Add(light);
            }
            foreach (var light in _expired) _slots.Remove(light);
        }

        private void ClearSlots()
        {
            foreach (var slot in _slots.Values) ReleaseCube(slot);
            _slots.Clear();
            _expired.Clear();
        }

        private static void ReleaseCube(Slot slot)
        {
            slot.Ready = false;
            if (slot.Cube == null) return;
            slot.Cube.Release();
            Object.Destroy(slot.Cube);
            slot.Cube = null;
        }

        private bool TryEnsureCube(Slot slot, double now)
        {
            if (slot.Cube != null && slot.Cube.IsCreated()) return true;
            ReleaseCube(slot);
            try
            {
                slot.Cube = CreateCube();
                slot.RetryAfter = 0f;
                return true;
            }
            catch (Exception ex)
            {
                slot.RetryAfter = now + AllocationRetrySeconds;
                if (now >= _nextAllocationWarning)
                {
                    _log.LogWarning($"Dynamic Lights could not allocate a shadow map: {ex.Message}");
                    _nextAllocationWarning = slot.RetryAfter;
                }
                return false;
            }
        }

        private void MiniatureChanged(Bounds bounds)
        {
            foreach (var slot in _slots.Values)
                if (slot.Ready && bounds.Intersects(slot.Influence))
                    slot.MiniatureDirty = true;
        }

        private void ZoneChanged(ZonePresentation zone)
        {
            Bounds bounds = zone.ZoneBoundsWithOverlap;
            foreach (var slot in _slots.Values)
                if (slot.Ready && bounds.Intersects(slot.Influence))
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
            // R holds board distance squared. G holds the miniature distance subtracted from 8192.
            var format = SystemInfo.IsFormatSupported(GraphicsFormat.R32G32_SFloat, FormatUsage.Blend)
                ? GraphicsFormat.R32G32_SFloat : GraphicsFormat.R32G32B32A32_SFloat;
            var cube = new RenderTexture(_resolution, _resolution, 24, format, 0)
            {
                name = "Dynamic Lights shadow map",
                dimension = TextureDimension.Cube,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
                autoGenerateMips = false
            };
            try
            {
                if (cube.Create()) return cube;
                throw new InvalidOperationException("Could not allocate a shadow cubemap.");
            }
            catch
            {
                Object.Destroy(cube);
                throw;
            }
        }

        public void Dispose()
        {
            if (_board != null) UseBoard(null);
            else ClearSlots();
            if (_cameraObject != null) Object.Destroy(_cameraObject);
            if (_occluder != null) Object.Destroy(_occluder);
            if (_floorMaterial != null) Object.Destroy(_floorMaterial);
        }
    }
}
