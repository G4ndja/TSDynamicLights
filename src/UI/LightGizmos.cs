using System.Collections.Generic;
using UnityEngine;

namespace TSDynamicLights
{
    internal static class LightGizmos
    {
        private const int Sides = 24;

        public static void Draw(Camera camera, IReadOnlyList<LightEntry> lights, LightEntry selected, GUIStyle label)
        {
            if (camera == null) return;
            Rect viewport = Viewport();
            GUI.BeginGroup(viewport);
            Color previous = GUI.color;
            for (int i = 0; i < lights.Count; ++i)
            {
                var light = lights[i];
                if (!Project(camera, viewport.size, light.Position, out Vector2 centre) ||
                    !new Rect(0, 0, viewport.width, viewport.height).Contains(centre))
                    continue;

                bool focused = ReferenceEquals(light, selected);
                Color color = Color.Lerp(light.Color, Color.white, 0.34f);
                color.a = light.Enabled ? (focused ? 1f : 0.77f) : 0.45f;
                GUI.color = color;
                Segment(camera, viewport.size, light.Position, light.Anchor, 1.5f);
                if (light.Kind == LightKind.Spot)
                    Cone(camera, viewport.size, light, focused);
                else if (focused)
                    Ring(camera, viewport.size, light.Position, Vector3.right, Vector3.forward, light.Range);

                GUI.color = new Color(0.05f, 0.08f, 0.13f, 0.92f);
                GUI.DrawTexture(new Rect(centre.x - 7, centre.y - 7, 14, 14), Texture2D.whiteTexture);
                GUI.color = color;
                GUI.DrawTexture(new Rect(centre.x - 4, centre.y - 4, 8, 8), Texture2D.whiteTexture);
                GUI.color = Color.white;
                GUI.Label(new Rect(centre.x + 10, centre.y - 12, 178, 23), light.Name, label);
            }
            GUI.color = previous;
            GUI.EndGroup();
        }

        public static LightEntry Pick(Camera camera, IReadOnlyList<LightEntry> lights, Vector2 cursor)
        {
            if (camera == null) return null;
            Rect viewport = Viewport();
            if (!viewport.Contains(cursor)) return null;
            cursor -= viewport.position;
            LightEntry selected = null;
            float maxDistance = 18f * 18f;
            for (int i = 0; i < lights.Count; ++i)
            {
                var light = lights[i];
                if (!Project(camera, viewport.size, light.Position, out Vector2 centre)) continue;
                float distance = (cursor - centre).sqrMagnitude;
                if (distance >= maxDistance) continue;
                selected = light;
                maxDistance = distance;
            }
            return selected;
        }

        internal static Rect Viewport()
        {
            var viewport = GUIManager.HasInstance ? GUIManager.GameViewport : null;
            if (viewport == null) return new Rect(0, 0, Screen.width, Screen.height);
            Rect rect = viewport.GetCurrentRect();
            return new Rect(rect.xMin, Screen.height - rect.yMax, rect.width, rect.height);
        }

        private static void Cone(Camera camera, Vector2 viewport, LightEntry light, bool selected)
        {
            Vector3 position = light.Position;
            Vector3 direction = light.Direction;
            Quaternion rotation = light.Rotation;
            Vector3 right = rotation * Vector3.right;
            Vector3 up = rotation * Vector3.up;
            float distance = selected ? light.Range : Mathf.Min(light.Range, 3f);
            float halfAngle = light.Angle * 0.5f * Mathf.Deg2Rad;
            Vector3 tip = position + direction * (distance * Mathf.Cos(halfAngle));
            float radius = distance * Mathf.Sin(halfAngle);
            Segment(camera, viewport, position, position + direction * distance, 2f);
            if (selected)
            {
                Ring(camera, viewport, tip, right, up, radius);
                Segment(camera, viewport, position, tip + right * radius, 1.25f);
                Segment(camera, viewport, position, tip - right * radius, 1.25f);
                Segment(camera, viewport, position, tip + up * radius, 1.25f);
                Segment(camera, viewport, position, tip - up * radius, 1.25f);
                Segment(camera, viewport, tip + up * radius * 0.76f, tip + up * radius, 3f);
            }
            else
            {
                Segment(camera, viewport, position, tip + right * radius, 1.25f);
                Segment(camera, viewport, position, tip - right * radius, 1.25f);
            }
            Vector3 head = position + direction * distance;
            float arrow = Mathf.Min(0.35f, distance * 0.18f);
            Vector3 neck = head - direction * arrow;
            Segment(camera, viewport, head, neck + right * arrow * 0.45f, 2f);
            Segment(camera, viewport, head, neck - right * arrow * 0.45f, 2f);
            Segment(camera, viewport, head, neck + up * arrow * 0.45f, 2f);
            Segment(camera, viewport, head, neck - up * arrow * 0.45f, 2f);
        }

        private static void Ring(Camera camera, Vector2 viewport, Vector3 centre, Vector3 x, Vector3 y, float radius)
        {
            Vector3 last = centre + x * radius;
            for (int i = 1; i <= Sides; ++i)
            {
                float angle = 2f * Mathf.PI * i / Sides;
                Vector3 next = centre + (Mathf.Cos(angle) * x + Mathf.Sin(angle) * y) * radius;
                Segment(camera, viewport, last, next, 1.25f);
                last = next;
            }
        }

        private static void Segment(Camera camera, Vector2 viewport, Vector3 begin, Vector3 end, float width)
        {
            if (!Project(camera, viewport, begin, out Vector2 a) ||
                !Project(camera, viewport, end, out Vector2 b))
                return;
            Line(a, b, width);
        }

        internal static void Line(Vector2 a, Vector2 b, float width)
        {
            Vector2 delta = b - a;
            if (delta.sqrMagnitude < 0.25f) return;
            Matrix4x4 previous = GUI.matrix;
            GUIUtility.RotateAroundPivot(Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg, a);
            GUI.DrawTexture(new Rect(a.x, a.y - width * 0.5f, delta.magnitude, width), Texture2D.whiteTexture);
            GUI.matrix = previous;
        }

        private static bool Project(Camera camera, Vector2 viewport, Vector3 world, out Vector2 screen)
        {
            Vector3 p = camera.WorldToViewportPoint(world);
            screen = new Vector2(p.x * viewport.x, (1f - p.y) * viewport.y);
            return p.z >= camera.nearClipPlane && p.z <= camera.farClipPlane;
        }
    }
}
