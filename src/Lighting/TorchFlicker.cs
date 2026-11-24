using UnityEngine;

namespace TSDynamicLights
{
    internal static class TorchFlicker
    {
        public const float MotionRadius = 0.14f;
        private const float FlickerSpeed = 0.7f;

        public static void Sample(string id, float time, Color tint, bool linear,
            out Vector3 offset, out Color color, out float intensity)
        {
            // Saved light IDs make each flame independent without consuming Unity's random state.
            uint seed = 2166136261u;
            foreach (char character in id ?? string.Empty)
                seed = unchecked((seed ^ character) * 16777619u);
            float x = ((seed & 0xffffu) / 65536f) * 127f;
            float y = ((seed >> 16) / 65536f) * 127f;

            float flickerTime = time * FlickerSpeed;
            float flame = Noise(flickerTime * 1.8f, 0f);
            float flutter = Noise(flickerTime * 8.3f, 12f);
            offset = new Vector3(0.085f * Noise(time * 1.3f, 25f),
                0.065f * Noise(time * 1.9f, 42f), 0.085f * Noise(time * 1.1f, 58f));
            intensity = 1f + 0.13f * flame + 0.14f * flutter;
            float temperature = 3050f + 580f * flame + 420f * flutter;
            Color flameTint = Mathf.CorrelatedColorTemperatureToRGB(temperature);
            if (!linear) flameTint = flameTint.gamma;
            color = tint * Color.Lerp(Color.white, flameTint, 0.73f);

            float Noise(float sample, float channel) => Mathf.Clamp01(Mathf.PerlinNoise(x + channel, y + sample)) * 2f - 1f;
        }
    }
}
