using System;
using Microsoft.Xna.Framework;

namespace FSO.Common.Utils
{
    /// <summary>
    /// TAA sub-pixel jitter: cycled Halton(2,3). (The class name is historical: an R2 sequence was
    /// used first and drifted directionally under recency-weighted accumulation.)
    /// </summary>
    public static class R2Jitter
    {
        /// <summary>
        /// n'th cycled Halton(2,3) sample as a sub-pixel offset in [-0.5, +0.5).
        /// renderScale is PPXDepthEngine.SSAA (&lt;1 upscale, 1 native, &gt;1 supersample).
        /// </summary>
        public static Vector2 SampleHalton(int n, float renderScale)
        {
            int cycle = HaltonCycle(renderScale);
            int i = (n % cycle) + 1; // skip the degenerate 0th sample (origin)
            return new Vector2(HaltonValue(i, 2) - 0.5f, HaltonValue(i, 3) - 0.5f);
        }

        /// <summary>
        /// Jitter cycle length: DLSS/FSR2 phase count, 8 * ceil((1/renderScale)^2).
        /// </summary>
        public static int HaltonCycle(float renderScale)
        {
            float upscale = (renderScale > 0f && renderScale < 1f) ? (1f / renderScale) : 1f;
            return 8 * Math.Max(1, (int)Math.Ceiling(upscale * upscale));
        }

        // radical inverse (van der Corput) in the given base
        private static float HaltonValue(int index, int b)
        {
            float f = 1f, r = 0f;
            while (index > 0)
            {
                f /= b;
                r += f * (index % b);
                index /= b;
            }
            return r;
        }
    }
}
