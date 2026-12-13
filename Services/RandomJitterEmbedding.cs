using System;

namespace gated.Services;

internal static class RandomJitterEmbedding
{
    public static float[] Create(int count, double center, double maximumOffset, Random? random = null)
    {
        if (count < 0 || !double.IsFinite(center) || !double.IsFinite(maximumOffset) || maximumOffset < 0 ||
            Math.Abs(center) + maximumOffset > float.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(maximumOffset), "Jitter parameters must produce finite values.");

        random ??= Random.Shared;
        var values = new float[count];
        for (int i = 0; i < values.Length; i += 2)
        {
            double radius = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble()));
            double angle = 2 * Math.PI * random.NextDouble();
            double first = Math.Clamp(radius * Math.Cos(angle) / 3, -1, 1);
            values[i] = (float)(center + first * maximumOffset);
            if (i + 1 < values.Length)
            {
                double second = Math.Clamp(radius * Math.Sin(angle) / 3, -1, 1);
                values[i + 1] = (float)(center + second * maximumOffset);
            }
        }
        return values;
    }
}
