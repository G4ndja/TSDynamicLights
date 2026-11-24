using System.Collections.Generic;
using UnityEngine;

namespace TSDynamicLights
{
    internal sealed class LightTransformGizmo
    {
        private const int RingSides = 40;
        private const float HandleSize = 66f;
        private static readonly Vector3[] Axes = { Vector3.right, Vector3.up, Vector3.forward };
        private static readonly Color[] Colors = { new Color32(255, 97, 101, 255),
            new Color32(130, 233, 114, 255), new Color32(111, 168, 255, 255) };
        private static readonly string[] Names = { "X", "Y", "Z" };

        private readonly struct Segment
        {
            public readonly int Axis;
            public readonly Vector2 Start, End;

            public Segment(int axis, Vector2 start, Vector2 end)
            {
                Axis = axis;
                Start = start;
                End = end;
            }
        }

        private readonly List<Segment> _segments = new List<Segment>(3 * RingSides);
        private readonly Vector2[] _labels = new Vector2[3];
        private readonly Vector2[] _moveDirections = new Vector2[3];
        private readonly float[] _moveScales = new float[3];
        private LightEntry _dragLight;
        private Vector3 _pivot, _startAnchor, _startDirection, _startUp, _startRadial;
        private Quaternion _startRotation;
        private Vector2 _startMouse, _screenDirection;
        private float _worldPerPixel;
        private int _axis;
        private bool _rotateInPlane;
        private bool _changed;

        public bool Rotate { get; set; }
        public bool Dragging => _dragLight != null;

        public bool Begin(Camera camera, LightEntry light, Vector2 mouse)
        {
            Rect viewport = LightGizmos.Viewport();
            if (!viewport.Contains(mouse) || !Build(camera, light, viewport, out Vector2 centre))
                return false;
            if ((mouse - centre).sqrMagnitude < 14f * 14f) return false;

            int hit = -1;
            float nearest = 9f * 9f;
            Vector2 tangent = default;
            foreach (var segment in _segments)
            {
                Vector2 side = segment.End - segment.Start;
                float lengthSq = side.sqrMagnitude;
                if (lengthSq < 1f) continue;
                float along = Mathf.Clamp01(Vector2.Dot(mouse - segment.Start, side) / lengthSq);
                float distance = (mouse - segment.Start - side * along).sqrMagnitude;
                if (distance >= nearest) continue;
                nearest = distance;
                hit = segment.Axis;
                tangent = side.normalized;
            }
            if (hit < 0) return false;

            _dragLight = light;
            _axis = hit;
            _pivot = light.Position;
            _startAnchor = light.Anchor;
            _startDirection = light.Direction;
            _startUp = light.Up;
            _startRotation = light.Rotation;
            _startMouse = mouse;
            _changed = false;
            _screenDirection = Rotate ? tangent : _moveDirections[hit];
            _worldPerPixel = _moveScales[hit];
            _rotateInPlane = Rotate && TryRadial(camera, viewport, mouse, out _startRadial);
            return true;
        }

        public void Drag(Camera camera, Vector2 mouse)
        {
            if (!Dragging || camera == null) return;
            float pixels = Vector2.Dot(mouse - _startMouse, _screenDirection);
            Vector3 axis = Axes[_axis];
            if (Rotate)
            {
                float degrees;
                if (_rotateInPlane)
                {
                    if (!TryRadial(camera, LightGizmos.Viewport(), mouse, out Vector3 radial)) return;
                    degrees = Vector3.SignedAngle(_startRadial, radial, axis);
                }
                else
                    degrees = pixels * (Mathf.Rad2Deg / HandleSize);

                if (Mathf.Abs(degrees) < 0.005f && !_changed) return;
                _dragLight.SetRotation(Quaternion.AngleAxis(degrees, axis) * _startRotation);
            }
            else
            {
                Vector3 anchor = _startAnchor + axis * (pixels * _worldPerPixel);
                anchor[_axis] = Mathf.Clamp(anchor[_axis], -16384f, 16384f);
                if (anchor == _dragLight.Anchor) return;
                _dragLight.Anchor = anchor;
            }
            _changed = true;
        }

        public bool End(bool cancel)
        {
            if (!Dragging) return false;
            if (cancel)
            {
                _dragLight.Anchor = _startAnchor;
                _dragLight.Direction = _startDirection;
                _dragLight.Up = _startUp;
            }
            _dragLight = null;
            return _changed && !cancel;
        }

        public void Draw(Camera camera, LightEntry light, GUIStyle label)
        {
            Rect viewport = LightGizmos.Viewport();
            if (!Build(camera, light, viewport, out Vector2 centre)) return;

            GUI.BeginGroup(viewport);
            Color previous = GUI.color;
            foreach (var segment in _segments)
            {
                Vector2 a = segment.Start - viewport.position;
                Vector2 b = segment.End - viewport.position;
                GUI.color = new Color(0.04f, 0.07f, 0.10f, 0.9f);
                LightGizmos.Line(a, b, 5f);
            }
            foreach (var segment in _segments)
            {
                int axis = segment.Axis;
                Vector2 a = segment.Start - viewport.position;
                Vector2 b = segment.End - viewport.position;
                GUI.color = Dragging && axis == _axis ? Color.white : Colors[axis];
                LightGizmos.Line(a, b, 2.5f);
                if (!Rotate)
                {
                    Vector2 direction = _moveDirections[axis];
                    Vector2 side = new Vector2(-direction.y, direction.x);
                    LightGizmos.Line(b, b - direction * 11f + side * 5f, 3f);
                    LightGizmos.Line(b, b - direction * 11f - side * 5f, 3f);
                }
            }

            if (Rotate)
            {
                float worldSize = PixelScale(camera, viewport, light.Position) * HandleSize;
                Vector3 forward = light.Direction * (worldSize * 0.63f);
                Vector3 up = light.Rotation * Vector3.up * (worldSize * 0.43f);
                GUI.color = Color.white;
                Vector2 origin = centre - viewport.position;
                if (Project(camera, viewport, light.Position + forward, out Vector2 tip))
                    LightGizmos.Line(origin, tip - viewport.position, 3f);
                if (Project(camera, viewport, light.Position + up, out Vector2 top))
                    LightGizmos.Line(origin, top - viewport.position, 1.5f);
            }

            for (int axis = 0; axis < Axes.Length; ++axis)
            {
                Vector2 at = _labels[axis] - viewport.position;
                Rect caption = new Rect(at.x - 10f, at.y - 10f, 20f, 20f);
                GUI.color = new Color(0.04f, 0.07f, 0.10f, 0.9f);
                GUI.DrawTexture(caption, Texture2D.whiteTexture);
                GUI.color = Dragging && axis == _axis ? Color.white : Colors[axis];
                GUI.Label(caption, Names[axis], label);
            }
            GUI.color = previous;
            GUI.EndGroup();
        }

        private bool Build(Camera camera, LightEntry light, Rect viewport, out Vector2 centre)
        {
            centre = default;
            _segments.Clear();
            if (camera == null || light == null || viewport.height < 1f || viewport.width < 1f ||
                !Project(camera, viewport, light.Position, out centre) || !viewport.Contains(centre))
                return false;

            Vector3 position = light.Position;
            float pixel = PixelScale(camera, viewport, position);
            for (int axis = 0; axis < Axes.Length; ++axis)
            {
                if (Rotate) BuildRing(camera, viewport, position, pixel * HandleSize, centre, axis);
                else BuildArrow(camera, viewport, position, pixel, centre, axis);
            }
            return true;
        }

        private void BuildArrow(Camera camera, Rect viewport, Vector3 position, float pixel, Vector2 centre, int axis)
        {
            float sample = pixel * HandleSize * 0.6f;
            Vector2 projected = Project(camera, viewport, position + Axes[axis] * sample, out Vector2 endpoint)
                ? endpoint - centre : Vector2.zero;
            float length = projected.magnitude;
            Vector2 direction = length >= 12f ? projected / length : Vector2.zero;
            float scale = length >= 12f ? sample / length : pixel * 1.65f;
            if (length >= 12f && !ClearAxis(direction, axis) && ClearAxis(-direction, axis))
            {
                direction = -direction;
                scale = -scale;
            }
            if (length < 12f || !ClearAxis(direction, axis))
            {
                for (int step = 0; step < 8; ++step)
                {
                    float angle = (axis * 2 + step) * (Mathf.PI * 0.25f);
                    direction = new Vector2(Mathf.Cos(angle), -Mathf.Sin(angle));
                    if (ClearAxis(direction, axis)) break;
                }
            }

            _moveDirections[axis] = direction;
            _moveScales[axis] = scale;
            _labels[axis] = centre + direction * (HandleSize + 13f);
            _segments.Add(new Segment(axis, centre + direction * 11f, centre + direction * HandleSize));
        }

        private bool ClearAxis(Vector2 direction, int axis)
        {
            for (int i = 0; i < axis; ++i)
                if (Vector2.Dot(direction, _moveDirections[i]) > 0.94f) return false;
            return true;
        }

        private void BuildRing(Camera camera, Rect viewport, Vector3 position, float radius, Vector2 centre, int axis)
        {
            Vector3 u = axis == 0 ? Vector3.up : Vector3.right;
            Vector3 v = Vector3.Cross(Axes[axis], u);
            bool previousVisible = Project(camera, viewport, position + u * radius, out Vector2 previous);
            Vector2 preferred = axis == 0 ? new Vector2(-1, 0.3f) : axis == 1 ? Vector2.up : new Vector2(1, -0.35f);
            Vector2 caption = centre + preferred * HandleSize;
            float best = float.NegativeInfinity;
            for (int i = 1; i <= RingSides; ++i)
            {
                float angle = i * (2f * Mathf.PI / RingSides);
                Vector3 point = position + radius * (u * Mathf.Cos(angle) + v * Mathf.Sin(angle));
                bool visible = Project(camera, viewport, point, out Vector2 next);
                if (visible && previousVisible) _segments.Add(new Segment(axis, previous, next));
                float rank = Vector2.Dot(next - centre, preferred);
                if (visible && rank > best)
                {
                    best = rank;
                    caption = next;
                }
                previous = next;
                previousVisible = visible;
            }
            _labels[axis] = caption + (caption - centre).normalized * 12f;
        }

        private bool TryRadial(Camera camera, Rect viewport, Vector2 mouse, out Vector3 radial)
        {
            Vector3 normal = Axes[_axis];
            Vector2 uv = (mouse - viewport.position) / viewport.size;
            Ray ray = camera.ViewportPointToRay(new Vector3(uv.x, 1f - uv.y));
            var plane = new Plane(normal, _pivot);
            if (Mathf.Abs(Vector3.Dot(ray.direction, normal)) > 0.14f && plane.Raycast(ray, out float distance))
            {
                radial = ray.GetPoint(distance) - _pivot;
                return radial.sqrMagnitude > 0.000001f;
            }
            radial = default;
            return false;
        }

        private static float PixelScale(Camera camera, Rect viewport, Vector3 world)
        {
            float depth = camera.orthographic ? 1f : camera.WorldToViewportPoint(world).z;
            return 2f * depth / (viewport.height * Mathf.Abs(camera.projectionMatrix.m11));
        }

        private static bool Project(Camera camera, Rect viewport, Vector3 world, out Vector2 screen)
        {
            Vector3 point = camera.WorldToViewportPoint(world);
            screen = viewport.position + new Vector2(point.x * viewport.width, (1f - point.y) * viewport.height);
            return point.z > camera.nearClipPlane && point.z < camera.farClipPlane;
        }
    }
}
