using UnityEngine;

namespace TSDynamicLights
{
    internal static class TorchFlicker
    {
        public const float MotionRadius = 0.11f;
        private const float FlickerSpeed = 0.7f;

        // One sample per torch/time for face selection, capture and shading.
        // Keep it on the light so board changes and deletions need no cache sweep.
        internal struct Motion
        {
            private string _id;
            private float _time;
            private Vector3 _offset;
            public Vector2 NoiseSeed { get; private set; }

            public Vector3 GetOffset(string id, float time)
            {
                if (_id != id)
                {
                    _id = id;
                    NoiseSeed = Seed(id);
                    _time = float.NaN;
                }
                if (_time != time)
                {
                    _time = time;
                    _offset = Offset(NoiseSeed, time);
                }
                return _offset;
            }
        }

        public static void Sample(LightEntry light, float time, Color tint, bool linear,
            out Vector3 offset, out Color color, out float intensity)
        {
            offset = light.Motion.GetOffset(light.Id, time);
            Vector2 seed = light.Motion.NoiseSeed;
            float flickerTime = time * FlickerSpeed;
            float flame = Noise(seed, flickerTime * 1.8f, 0f);
            float flutter = Noise(seed, flickerTime * 8.3f, 12f);
            intensity = 1f + 0.13f * flame + 0.14f * flutter;
            float temperature = 3050f + 580f * flame + 420f * flutter;
            Color flameTint = Mathf.CorrelatedColorTemperatureToRGB(temperature);
            if (!linear) flameTint = flameTint.gamma;
            color = tint * Color.Lerp(Color.white, flameTint, 0.73f);
        }

        private static Vector3 Offset(Vector2 seed, float time) => new Vector3(
            0.07f * Noise(seed, time * 1.3f, 25f),
            0.0425f * Noise(seed, time * 1.9f, 42f),
            0.07f * Noise(seed, time * 1.1f, 58f));

        private static float Noise(Vector2 seed, float sample, float channel) =>
            Mathf.Clamp01(Mathf.PerlinNoise(seed.x + channel, seed.y + sample)) * 2f - 1f;

        private static Vector2 Seed(string id)
        {
            // Saved light IDs keep flames independent without consuming Unity's random state.
            uint hash = 2166136261u;
            foreach (char character in id ?? string.Empty)
                hash = unchecked((hash ^ character) * 16777619u);
            return new Vector2(hash & 0xffffu, hash >> 16) * (127f / 65536f);
        }
    }
}
