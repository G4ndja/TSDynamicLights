using UnityEngine;

namespace TSDynamicLights
{
    internal static class TorchFlicker
    {
        public const float MotionRadius = 0.11f;
        private const float FlickerSpeed = 0.7f;

        public static Vector3 Offset(string id, float time) => Offset(Seed(id), time);

        public static void Sample(string id, float time, Color tint, bool linear,
            out Vector3 offset, out Color color, out float intensity)
        {
            Vector2 seed = Seed(id);
            float flickerTime = time * FlickerSpeed;
            float flame = Noise(seed, flickerTime * 1.8f, 0f);
            float flutter = Noise(seed, flickerTime * 8.3f, 12f);
            offset = Offset(seed, time);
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
