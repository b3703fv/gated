using System;
using System.Collections.Generic;
using Avalonia;

namespace gated.Services;

internal static class AutofluorescenceCorrection
{
    public static IReadOnlyList<Point> Correct(float[] primary, float[] detector, float[] reference,
        double primarySlope, double detectorSlope)
    {
        var points = new List<Point>();
        for (int i = 0; i < Math.Min(primary.Length, Math.Min(detector.Length, reference.Length)); i++)
        {
            if (!float.IsFinite(primary[i]) || !float.IsFinite(detector[i]) || !float.IsFinite(reference[i])) continue;
            points.Add(new Point(primary[i] - primarySlope * reference[i], detector[i] - detectorSlope * reference[i]));
        }
        return points;
    }
}
