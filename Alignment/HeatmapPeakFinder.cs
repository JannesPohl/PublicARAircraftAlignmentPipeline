using System.Collections.Generic;

using UnityEngine;

/// <summary>
/// Finds local-maxima peaks above a threshold in a Stage 1 heatmap tensor.
/// </summary>
public static class HeatmapPeakFinder
{
    public struct Peak
    {
        public int HeatmapX;
        public int HeatmapY;
        public float Value;
    }

    /// <summary>Scans a (1,1,H,W) heatmap for local maxima above threshold. A cell qualifies if >= all neighbors and strictly greater than at least one (avoids plateau duplicates).</summary>
    public static List<Peak> FindPeaks(Unity.InferenceEngine.Tensor<float> heatmap, float threshold, int minPixelSeparation = 2)
    {
        int height = heatmap.shape[2];
        int width = heatmap.shape[3];

        var candidates = new List<Peak>();

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                float v = heatmap[0, 0, y, x];
                if (v < threshold)
                {
                    continue;
                }

                if (IsLocalMaximum(heatmap, x, y, width, height, v))
                {
                    candidates.Add(new Peak { HeatmapX = x, HeatmapY = y, Value = v });
                }
            }
        }

        // suppress near-duplicate peaks, keeping the strongest within minPixelSeparation
        candidates.Sort((a, b) => b.Value.CompareTo(a.Value));
        var accepted = new List<Peak>();
        foreach (var candidate in candidates)
        {
            bool tooClose = false;
            foreach (var kept in accepted)
            {
                float dx = candidate.HeatmapX - kept.HeatmapX;
                float dy = candidate.HeatmapY - kept.HeatmapY;
                if (dx * dx + dy * dy < minPixelSeparation * minPixelSeparation)
                {
                    tooClose = true;
                    break;
                }
            }
            if (!tooClose)
            {
                accepted.Add(candidate);
            }
        }

        return accepted;
    }

    private static bool IsLocalMaximum(Unity.InferenceEngine.Tensor<float> heatmap, int x, int y, int width, int height, float centerValue)
    {
        bool strictlyGreaterThanOne = false;

        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx == 0 && dy == 0) continue;

                int nx = x + dx;
                int ny = y + dy;
                if (nx < 0 || nx >= width || ny < 0 || ny >= height) continue;

                float neighborValue = heatmap[0, 0, ny, nx];
                if (neighborValue > centerValue)
                {
                    return false;
                }
                if (neighborValue < centerValue)
                {
                    strictlyGreaterThanOne = true;
                }
            }
        }

        return strictlyGreaterThanOne;
    }
}