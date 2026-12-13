using System;
using System.Collections.Generic;
using BepInEx.Logging;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace TSDynamicLights.Rendering
{
    internal readonly struct ShadowCandidate
    {
        public readonly LightEntry Light;
        public readonly Vector4 ViewportRect;

        public ShadowCandidate(LightEntry light, Vector4 viewportRect)
        {
            Light = light;
            ViewportRect = viewportRect;
        }
    }

    internal sealed class ShadowCache : IDisposable
    {
        private static readonly System.Reflection.FieldInfo BatchShadows = typeof(SharedBatchRenderer).GetField(
            "_shadowRenderingEnabled", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        private const float IdleSeconds = 5f;
        private const float AllocationRetrySeconds = 5f;
        private const double DefaultRefreshInterval = 1.0 / 30;
        // Tiny deadband (0.3 mm) only skips paused/identical time while allowing smooth 30/60 Hz motion.
        private const float TorchCaptureDistanceSquared = 0.0003f * 0.0003f;
        // Maximum pixels rasterized across two captures in a single frame (equivalent to two 6-face 512 cubemaps).
        private const int MaxDualCapturePixelsPerFrame = 2 * 6 * 512 * 512;

        private sealed class Slot
        {
            public readonly LightEntry Owner;
            public readonly Func<RenderTexture> EnsureMini;
            public double MiniRetryAfter;

            public Slot(ShadowCache cache, LightEntry light)
            {
                Owner = light;
                EnsureMini = () => cache.TryEnsureMiniatureCube(this, Time.unscaledTimeAsDouble);
            }

            public RenderTexture Cube;
            public RenderTexture MiniatureCube;
            public int SlotResolution;
            public int TargetResolution;
            public Vector3 Position;
            public Vector3 CaptureOrigin;
            public Vector3 Direction;
            public float Range;
            public float Angle;
            public LightKind Kind;
            public Bounds Influence;
            public bool Dirty;
            public int NeededFaces = 63;
            public int CapturedFaces;
            public int DirtyMiniatureFaces;
            public int PopulatedMiniatureFaces;
            public bool Ready;
            public bool Torch;
            public double LastUsed;
            public double DowngradeCandidateSince;
            public int LastCaptureFrame = -1;
            public int LastBoardCaptureFrame = -1;
            public double NextMiniatureCapture;
            public double NextTorchCapture;
            public double RetryAfter;

            public bool Matches(LightEntry light) => Position == light.Position && Range == light.Range &&
                Torch == light.IsTorch && Kind == light.Kind &&
                (Kind == LightKind.Point || (Direction == light.Direction && Angle == light.Angle));
        }

        private readonly Dictionary<LightEntry, Slot> _slots = new Dictionary<LightEntry, Slot>();
        private readonly Dictionary<int, RenderTexture> _sharedDepths = new Dictionary<int, RenderTexture>();
        private readonly List<LightEntry> _expired = new List<LightEntry>();
        private readonly List<LightEntry> _lightBuffer = new List<LightEntry>();
        private int _resolution;
        private readonly Shader _lightingShader;
        private readonly ComputeShader _boardCullCompute;
        private readonly ManualLogSource _log;
        private BoardPresentation _board;
        private BoardOccluderCapture _capture;
        private Camera _camera;
        private GameObject _cameraObject;
        private Material _occluder, _floorMaterial;
        private int _occluderPass, _floorPass;
        private Mesh _floor;
        private bool _failed;
        private double _retryAt;
        private int _lastBoardRevision = int.MinValue;
        private double _pendingBoardSettleAt;
        private double _nextAllocationWarning;
        private double _refreshInterval = DefaultRefreshInterval;
        private readonly MiniatureCasters _minis = new MiniatureCasters();
        private readonly Action<Bounds> _miniatureChanged;
        private readonly Func<int, RenderTexture> _getDepthDelegate;

        public int Resolution => _resolution;
        public bool Available => !_failed;
        public MiniatureCasters Miniatures => _minis;

        public ShadowCache(int resolution, Shader lightingShader, ComputeShader boardCullCompute, ManualLogSource log)
        {
            _resolution = resolution;
            _lightingShader = lightingShader;
            _boardCullCompute = boardCullCompute;
            _log = log;
            _miniatureChanged = MiniatureChanged;
            _getDepthDelegate = GetSharedDepth;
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
                if (slot.Torch) slot.NextTorchCapture += shift;
            }
        }

        public void SetResolution(int resolution)
        {
            if (_resolution == resolution) return;
            _resolution = resolution;
            _failed = false;
            _nextAllocationWarning = 0;
            ClearSlots();
            ReleaseSharedDepths();
        }

        public void UseBoard(BoardPresentation board)
        {
            if (ReferenceEquals(_board, board)) return;
            if (_board != null) _board.OnZoneHasPresented -= ZoneChanged;
            _capture?.Dispose();
            _capture = null;
            _board = board;
            _failed = false;
            _lastBoardRevision = int.MinValue;
            _pendingBoardSettleAt = 0.0;
            _nextAllocationWarning = 0f;
            ClearSlots();
            ReleaseSharedDepths();
            if (_board != null) _board.OnZoneHasPresented += ZoneChanged;
        }

        public void Update(Camera mainCamera, Plane[] cameraPlanes, IReadOnlyList<ShadowCandidate> selected, Material miniatureMaterial)
        {
            if (_board == null) return;

            double now = Time.unscaledTimeAsDouble;
            if (_failed && now >= _retryAt)
            {
                _failed = false;
                InvalidateAllSlots();
            }
            if (selected.Count != 0 || _slots.Count != 0) CheckBoardEdits(now);
            Slot next = null;
            bool refreshBoard = false;
            int facesToRender = 0;
            bool resourcesReady = _boardCullCompute != null || (CameraController.HasInstance && ViewPointManager.HasInstance);
            if (!_failed && selected.Count != 0 && resourcesReady)
            {
                _lightBuffer.Clear();
                for (int i = 0; i < selected.Count; ++i)
                    _lightBuffer.Add(selected[i].Light);

                _minis.Update(_lightBuffer, _miniatureChanged, now, _refreshInterval);
                PrepareCandidates(mainCamera, cameraPlanes, selected, now);
                next = SelectNext(selected, now, true, out refreshBoard, out facesToRender);
            }
            ReleaseIdle(now);
            if (next == null) return;

            try
            {
                EnsureResources();
                if (!TryEnsureBoardCube(next, now)) return;
                int pixelsRendered = ExecuteSlotCapture(next, now, refreshBoard, facesToRender, miniatureMaterial);

                // On D3D11 at 60 Hz, allow a second update per frame when within the 512-equivalent pixel budget
                // (or whenever the second pass is a lightweight miniature-only refresh).
                if (!_capture.UsesCamera && _refreshInterval < DefaultRefreshInterval)
                {
                    var second = SelectNext(selected, now, false, out bool secondRefreshBoard, out int secondFaces);
                    if (second != null)
                    {
                        int secondRes = second.TargetResolution > 0 ? second.TargetResolution : _resolution;
                        int estimatedSecondPixels = secondRefreshBoard
                            ? CountBits(secondFaces) * secondRes * secondRes
                            : 0;
                        if ((!secondRefreshBoard || pixelsRendered + estimatedSecondPixels <= MaxDualCapturePixelsPerFrame) &&
                            TryEnsureBoardCube(second, now))
                        {
                            ExecuteSlotCapture(second, now, secondRefreshBoard, secondFaces, miniatureMaterial);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _failed = true;
                _retryAt = now + AllocationRetrySeconds;
                ClearSlots();
                ReleaseSharedDepths();
                _log.LogWarning($"Dynamic Lights will retry shadow capture: {ex}");
            }
        }

        private void PrepareCandidates(Camera mainCamera, Plane[] cameraPlanes, IReadOnlyList<ShadowCandidate> selected, double now)
        {
            for (int i = 0; i < selected.Count; ++i)
            {
                LightEntry light = selected[i].Light;
                if (!light.Enabled || light.Shadows == ShadowMode.Off) continue;
                if (!_slots.TryGetValue(light, out Slot slot))
                {
                    slot = new Slot(this, light);
                    _slots.Add(light, slot);
                }
                slot.LastUsed = now;
                bool lostMini = slot.PopulatedMiniatureFaces != 0 &&
                    (slot.MiniatureCube == null || !slot.MiniatureCube.IsCreated());
                if (lostMini || (slot.MiniRetryAfter > 0 && now >= slot.MiniRetryAfter))
                {
                    slot.PopulatedMiniatureFaces = 0;
                    slot.DirtyMiniatureFaces |= slot.CapturedFaces;
                    slot.MiniRetryAfter = 0;
                }

                Vector3 refOrigin = slot.Ready && slot.Matches(light) && !light.IsTorch
                    ? slot.CaptureOrigin
                    : TorchOrigin(light, now);
                int visibleFaces = LightVolume.VisibleShadowFaces(cameraPlanes, light, refOrigin);
                slot.NeededFaces = visibleFaces != 0 ? visibleFaces : LightVolume.ShadowFaces(light);

                // Static lights only upgrade resolution when zooming in (never wasting captures on zoom-out);
                // flickering torches adapt in both directions with hysteresis.
                int curRes = slot.Cube != null && slot.Cube.IsCreated() ? slot.SlotResolution : 0;
                int desired = LightVolume.SelectShadowResolution(light, mainCamera, selected[i].ViewportRect,
                    _resolution, curRes, true);
                if (curRes > 0 && desired < curRes)
                {
                    if (slot.DowngradeCandidateSince <= 0.0)
                        slot.DowngradeCandidateSince = now;
                    if (now - slot.DowngradeCandidateSince < 0.5)
                        desired = curRes;
                }
                else
                {
                    slot.DowngradeCandidateSince = 0.0;
                }
                slot.TargetResolution = desired;
            }
        }

        private int ExecuteSlotCapture(Slot slot, double now, bool refreshBoard, int facesToRender, Material miniatureMaterial)
        {
            var light = slot.Owner;
            bool incrementalFaces = refreshBoard && slot.Ready && !slot.Dirty && slot.Matches(light) &&
                slot.Cube != null && slot.SlotResolution == slot.TargetResolution &&
                (facesToRender & slot.CapturedFaces) == 0;

            Vector3 origin = refreshBoard
                ? (incrementalFaces ? slot.CaptureOrigin : TorchOrigin(light, now))
                : slot.CaptureOrigin;

            float far = light.Range + (light.IsTorch ? 2f * TorchFlicker.MotionRadius + 0.05f : 0.05f);
            _camera.farClipPlane = far;
            _camera.backgroundColor = new Color(3f * far * far + 1f, 0f, 0f, 0f);

            bool viaCamera = _capture.UsesCamera;
            bool toggleShadows = viaCamera && BatchShadows?.GetValue(null) is true;
            float previousDistance = viaCamera ? QualitySettings.shadowDistance : 0f;
            try
            {
                if (toggleShadows) SharedBatchRenderer.SetBatchShadowRenderingState(false);
                if (viaCamera) QualitySettings.shadowDistance = 0f;
                int populated = refreshBoard
                    ? _capture.Capture(_board, _camera, light, origin, facesToRender, slot.Cube,
                        GetSharedDepth(slot.SlotResolution), _occluder, _occluderPass, _floor, _floorMaterial,
                        _floorPass, _minis, miniatureMaterial, slot.EnsureMini, _getDepthDelegate)
                    : _capture.RefreshMiniatures(_camera, light, origin, facesToRender, _minis,
                        miniatureMaterial, slot.EnsureMini, _getDepthDelegate);
                slot.PopulatedMiniatureFaces = !refreshBoard || incrementalFaces
                    ? (slot.PopulatedMiniatureFaces & ~facesToRender) | populated
                    : populated;
            }
            finally
            {
                if (viaCamera) QualitySettings.shadowDistance = previousDistance;
                if (toggleShadows) SharedBatchRenderer.SetBatchShadowRenderingState(true);
            }

            slot.Position = light.Position;
            slot.CaptureOrigin = origin;
            slot.Range = light.Range;
            slot.Direction = light.Direction;
            slot.Angle = light.Angle;
            slot.Kind = light.Kind;
            slot.Influence = LightVolume.Bounds(light, origin);
            if (light.IsTorch) slot.Influence.Expand(4f * TorchFlicker.MotionRadius);
            slot.Torch = light.IsTorch;
            slot.LastCaptureFrame = Time.frameCount;

            if (refreshBoard)
            {
                slot.Dirty = false;
                slot.DirtyMiniatureFaces &= ~facesToRender;
                slot.CapturedFaces = incrementalFaces ? (slot.CapturedFaces | facesToRender) : facesToRender;
                slot.LastBoardCaptureFrame = slot.LastCaptureFrame;
                if (!incrementalFaces)
                    slot.NextTorchCapture = AdvanceDeadline(slot.NextTorchCapture, now, _refreshInterval);
                slot.NextMiniatureCapture = AdvanceDeadline(slot.NextMiniatureCapture, now, _refreshInterval);
            }
            else
            {
                slot.DirtyMiniatureFaces &= ~facesToRender;
                slot.NextMiniatureCapture = AdvanceDeadline(slot.NextMiniatureCapture, now, _refreshInterval);
            }

            slot.Ready = true;
            return refreshBoard ? CountBits(facesToRender) * slot.SlotResolution * slot.SlotResolution : 0;
        }

        public RenderTexture Map(LightEntry light, out Vector3 origin, out RenderTexture miniatureMap, out int miniatureFaceMask)
        {
            if (!_failed && _slots.TryGetValue(light, out Slot slot) && MapReady(slot, light))
            {
                origin = slot.CaptureOrigin;
                miniatureFaceMask = slot.MiniatureCube != null && slot.MiniatureCube.IsCreated()
                    ? slot.PopulatedMiniatureFaces
                    : 0;
                miniatureMap = miniatureFaceMask != 0 ? slot.MiniatureCube : null;
                return slot.Cube;
            }
            origin = default;
            miniatureMap = null;
            miniatureFaceMask = 0;
            return null;
        }

        private Slot SelectNext(IReadOnlyList<ShadowCandidate> selected, double now, bool includeRequired,
            out bool refreshBoard, out int facesToRender)
        {
            Slot required = null;
            int requiredFaces = 0;
            Slot miniature = null;
            int miniatureFaces = 0;
            Slot torch = null;
            int torchFaces = 0;

            for (int i = 0; i < selected.Count; ++i)
            {
                LightEntry light = selected[i].Light;
                if (!light.Enabled || light.Shadows == ShadowMode.Off) continue;
                if (!_slots.TryGetValue(light, out Slot slot)) continue;
                if (now < slot.RetryAfter) continue;

                bool matches = MapReady(slot, light);
                bool resChanged = matches && slot.TargetResolution > 0 && slot.SlotResolution != slot.TargetResolution;
                int missingFaces = matches && !slot.Dirty && !resChanged
                    ? (slot.NeededFaces & ~slot.CapturedFaces)
                    : 0;

                if (!matches || slot.Dirty || resChanged || missingFaces != 0)
                {
                    if (includeRequired && (required == null || slot.LastBoardCaptureFrame < required.LastBoardCaptureFrame))
                    {
                        required = slot;
                        requiredFaces = missingFaces != 0 && !(light.IsTorch && TorchMoved(slot, light, now))
                            ? missingFaces
                            : slot.NeededFaces;
                    }
                    continue;
                }

                if (slot.LastCaptureFrame == Time.frameCount) continue;

                int dueMiniFaces = slot.DirtyMiniatureFaces & slot.NeededFaces;
                if (dueMiniFaces != 0 && Due(now, slot.NextMiniatureCapture) &&
                    (miniature == null || slot.LastCaptureFrame < miniature.LastCaptureFrame))
                {
                    miniature = slot;
                    miniatureFaces = dueMiniFaces;
                }

                if ((torch == null || slot.LastBoardCaptureFrame < torch.LastBoardCaptureFrame) &&
                    TorchMoved(slot, light, now))
                {
                    torch = slot;
                    torchFaces = slot.NeededFaces;
                }
            }

            // A miniature-only pass never resets a torch's place in the full-capture queue.
            if (required != null)
            {
                refreshBoard = true;
                facesToRender = requiredFaces;
                return required;
            }
            if (torch != null && (miniature == null || torch.LastBoardCaptureFrame <= miniature.LastCaptureFrame))
            {
                refreshBoard = true;
                facesToRender = torchFaces;
                return torch;
            }
            refreshBoard = false;
            facesToRender = miniatureFaces;
            return miniature;
        }

        private static int CountBits(int mask)
        {
            int c = 0;
            while (mask != 0)
            {
                c += mask & 1;
                mask >>= 1;
            }
            return c;
        }

        private static bool Due(double now, double deadline) => now + 0.000001 >= deadline;

        private static double AdvanceDeadline(double deadline, double now, double interval)
        {
            // Preserve sub-frame lateness for the requested cadence, but skip missed ticks.
            return deadline > 0 && Due(now, deadline) && now - deadline < interval
                ? deadline + interval : now + interval;
        }

        private static Vector3 TorchOrigin(LightEntry light, double now) => light.IsTorch
            ? light.Position + light.Motion.GetOffset(light.Id, (float)now) : light.Position;

        private static bool TorchMoved(Slot slot, LightEntry light, double now) =>
            light.IsTorch && Due(now, slot.NextTorchCapture) &&
            (TorchOrigin(light, now) - slot.CaptureOrigin).sqrMagnitude >= TorchCaptureDistanceSquared;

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
                ReleaseSlotTextures(slot);
                _capture?.Release(light);
                _expired.Add(light);
            }
            foreach (var light in _expired) _slots.Remove(light);
            if (_slots.Count == 0 && _expired.Count != 0)
            {
                _capture?.Clear();
                _minis.Dispose();
                _lightBuffer.Clear();
                ReleaseSharedDepths();
            }
        }

        private void ClearSlots()
        {
            foreach (var slot in _slots.Values) ReleaseSlotTextures(slot);
            _capture?.Clear();
            _slots.Clear();
            _minis.Dispose();
            _lightBuffer.Clear();
            _expired.Clear();
        }

        private static void ReleaseSlotTextures(Slot slot)
        {
            slot.Ready = false;
            slot.CapturedFaces = 0;
            slot.PopulatedMiniatureFaces = 0;
            slot.SlotResolution = 0;
            if (slot.Cube != null)
            {
                slot.Cube.Release();
                Object.Destroy(slot.Cube);
                slot.Cube = null;
            }
            if (slot.MiniatureCube != null)
            {
                slot.MiniatureCube.Release();
                Object.Destroy(slot.MiniatureCube);
                slot.MiniatureCube = null;
            }
        }

        private void ReleaseSharedDepths()
        {
            foreach (var depth in _sharedDepths.Values)
            {
                if (depth != null)
                {
                    depth.Release();
                    Object.Destroy(depth);
                }
            }
            _sharedDepths.Clear();
        }

        private RenderTexture GetSharedDepth(int resolution)
        {
            if (_capture != null && _capture.UsesCamera) return null;
            if (_sharedDepths.TryGetValue(resolution, out RenderTexture existing) && existing != null && existing.IsCreated())
                return existing;
            if (existing != null)
            {
                existing.Release();
                Object.Destroy(existing);
                _sharedDepths.Remove(resolution);
            }

            // Shared scratch cubemap with 24-bit depth per active resolution; per-light cache cubes use depth=0
            // and receive rendered faces via fast GPU Graphics.CopyTexture.
            // D3D11 can copy one 2D color surface to any cubemap face. Keep a cube
            // fallback for devices without cross-type texture copies.
            bool flat = (SystemInfo.copyTextureSupport & CopyTextureSupport.DifferentTypes) != 0;
            var scratch = CreateCube(resolution, true, "Dynamic Lights shared capture scratch " + resolution, flat);
            _sharedDepths[resolution] = scratch;
            return scratch;
        }

        private bool TryEnsureBoardCube(Slot slot, double now)
        {
            int desired = slot.TargetResolution > 0 ? slot.TargetResolution : _resolution;
            if (slot.Cube != null && slot.Cube.IsCreated() && slot.SlotResolution == desired)
                return true;

            int desiredMiniRes = Mathf.Min(desired, 512);
            if (slot.MiniatureCube != null && slot.MiniatureCube.width != desiredMiniRes)
            {
                slot.MiniatureCube.Release();
                Object.Destroy(slot.MiniatureCube);
                slot.MiniatureCube = null;
                slot.PopulatedMiniatureFaces = 0;
            }
            if (slot.Cube != null)
            {
                slot.Cube.Release();
                Object.Destroy(slot.Cube);
                slot.Cube = null;
            }
            slot.Ready = false;
            slot.CapturedFaces = 0;
            slot.SlotResolution = 0;

            try
            {
                bool needOwnDepth = _capture != null && _capture.UsesCamera;
                slot.Cube = CreateCube(desired, needOwnDepth, "Dynamic Lights board shadow map");
                slot.SlotResolution = desired;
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

        private RenderTexture TryEnsureMiniatureCube(Slot slot, double now)
        {
            if (now < slot.MiniRetryAfter) return null;
            int miniRes = Mathf.Min(slot.SlotResolution > 0 ? slot.SlotResolution : _resolution, 512);
            if (slot.MiniatureCube != null && slot.MiniatureCube.IsCreated() && slot.MiniatureCube.width == miniRes)
                return slot.MiniatureCube;
            if (slot.MiniatureCube != null)
            {
                slot.MiniatureCube.Release();
                Object.Destroy(slot.MiniatureCube);
                slot.MiniatureCube = null;
            }
            try
            {
                bool needOwnDepth = _capture != null && _capture.UsesCamera;
                slot.PopulatedMiniatureFaces = 0;
                slot.MiniatureCube = CreateCube(miniRes, needOwnDepth, "Dynamic Lights miniature shadow map");
                return slot.MiniatureCube;
            }
            catch (Exception ex)
            {
                slot.MiniRetryAfter = now + AllocationRetrySeconds;
                if (now >= _nextAllocationWarning)
                {
                    _log.LogWarning($"Dynamic Lights could not allocate miniature shadow map: {ex.Message}");
                    _nextAllocationWarning = now + AllocationRetrySeconds;
                }
                return null;
            }
        }

        private void MiniatureChanged(Bounds bounds)
        {
            foreach (var slot in _slots.Values)
            {
                if (slot.Ready && bounds.Intersects(slot.Influence))
                {
                    slot.DirtyMiniatureFaces |= CubemapFaceCommands.IntersectingFaces(bounds, slot.CaptureOrigin, 63);
                }
            }
        }

        private void CheckBoardEdits(double now)
        {
            var boardModel = BoardSessionManager.HasInstance ? BoardSessionManager.Board : null;
            if (boardModel != null)
            {
                int rev = boardModel.SyncworthyGameEventsCounter;
                if (_lastBoardRevision != int.MinValue && rev != _lastBoardRevision)
                {
                    InvalidateAllSlots();
                    // Schedule one debounced follow-up refresh after drop-in / door / chest animations settle.
                    _pendingBoardSettleAt = now + 0.65;
                }
                _lastBoardRevision = rev;
            }
            if (_pendingBoardSettleAt > 0.0 && now >= _pendingBoardSettleAt)
            {
                _pendingBoardSettleAt = 0.0;
                InvalidateAllSlots();
            }
        }

        private void InvalidateAllSlots()
        {
            _capture?.InvalidateAll();
            foreach (var slot in _slots.Values)
                if (slot.Ready) slot.Dirty = true;
        }

        private void ZoneChanged(ZonePresentation zone)
        {
            Bounds bounds = zone.ZoneBoundsWithOverlap;
            _capture?.InvalidateZone(bounds);
            foreach (var slot in _slots.Values)
                if (slot.Ready && bounds.Intersects(slot.Influence))
                    slot.Dirty = true;
        }

        private void EnsureResources()
        {
            _capture ??= new BoardOccluderCapture(_board, _boardCullCompute,
                CameraController.HasInstance ? CameraController.Instance.CullingComputeShader : null);

            if (_camera == null)
            {
                if (_capture.UsesCustomCull && _lightingShader != null)
                {
                    _occluder = new Material(_lightingShader);
                    _occluderPass = BoardOccluderCapture.PassBoardDepth;
                    _floorMaterial = _occluder;
                    _floorPass = MiniatureCasters.PassMiniatureDepth;
                }
                else
                {
                    var manager = ViewPointManager.Instance;
                    _occluder = new Material(manager.TilePropOccluderShader) { enableInstancing = true };
                    _occluderPass = 0;
                    _floorMaterial = new Material(manager.StandardOccluderShader);
                    _floorPass = 0;
                }
                _cameraObject = new GameObject("Dynamic Lights shadow camera") { hideFlags = HideFlags.HideAndDontSave };
                Object.DontDestroyOnLoad(_cameraObject);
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
        }

        private static RenderTexture CreateCube(int resolution, bool withDepth, string name, bool flat = false)
        {
            var format = SystemInfo.IsFormatSupported(GraphicsFormat.R32_SFloat, FormatUsage.Render) &&
                         SystemInfo.IsFormatSupported(GraphicsFormat.R32_SFloat, FormatUsage.Sample)
                ? GraphicsFormat.R32_SFloat
                : GraphicsFormat.R32G32_SFloat;
            var cube = new RenderTexture(resolution, resolution, withDepth ? 24 : 0, format, 0)
            {
                name = name,
                dimension = flat ? TextureDimension.Tex2D : TextureDimension.Cube,
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
                useMipMap = false,
                autoGenerateMips = false
            };
            try
            {
                if (!cube.Create())
                    throw new InvalidOperationException("Could not allocate a shadow cubemap.");
                // Initialize all 6 faces to a large clear squared distance so uncaptured faces can never sample VRAM garbage.
                // Scratch is always cleared immediately before drawing a face.
                if (flat) return cube;
                var prev = RenderTexture.active;
                var clear = new Color(3f * 256f * 256f + 1f, 0f, 0f, 0f);
                try
                {
                    for (int f = 0; f < 6; ++f)
                    {
                        Graphics.SetRenderTarget(cube, 0, (CubemapFace)f);
                        GL.Clear(withDepth, true, clear);
                    }
                }
                finally
                {
                    RenderTexture.active = prev;
                }
                return cube;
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
            else
            {
                ClearSlots();
                ReleaseSharedDepths();
            }
            if (_cameraObject != null) Object.Destroy(_cameraObject);
            if (_floorMaterial != null && !ReferenceEquals(_floorMaterial, _occluder)) Object.Destroy(_floorMaterial);
            if (_occluder != null) Object.Destroy(_occluder);
        }
    }
}
