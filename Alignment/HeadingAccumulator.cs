using System.Collections.Generic;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>A Stage 2 heading reading paired with its source Stage 1 peak pixel, kept together so they can't drift out of sync.</summary>
    public readonly struct HeadingReading
    {
        public readonly Vector2 DxDy;
        public readonly Vector2Int PixelLocation;

        public HeadingReading(Vector2 dxDy, Vector2Int pixelLocation)
        {
            DxDy = dxDy;
            PixelLocation = pixelLocation;
        }
    }

    /// <summary>
    /// Accumulates Stage 2 (dx,dy) readings during the confirmation window
    /// and computes one robust final heading once confirmed (replaces
    /// taking a single fresh post-confirmation reading).
    ///
    /// Also tracks the pixel location of the most recent reading, as a
    /// fallback yaw-correction source if the final Stage 1 pass finds no
    /// peaks despite the window having confirmed earlier.
    ///
    /// POOLING: all readings across the window are pooled regardless of
    /// sample/peak, matching how Stage 1 already treats each peak as an
    /// independent detection elsewhere in the pipeline.
    ///
    /// ROBUST AVERAGE:
    ///   1. Convert each (dx,dy) to an angle via atan2.
    ///   2. Reference angle = circular mean (atan2 of summed unit vectors) -- wraparound-safe, unlike sorting raw angles.
    ///   3. Discard readings whose angular distance from the reference exceeds outlierThresholdDegrees.
    ///   4. Average the surviving direction vectors (normalized) for the final heading; magnitude is discarded since the only consumer (SkyMath.ApparentHeadingSimilarity) normalizes it anyway.
    /// </summary>
    public class HeadingAccumulator
    {
        private readonly List<HeadingReading> _readings = new List<HeadingReading>();
        private readonly float _outlierThresholdDegrees;

        public HeadingAccumulator(float outlierThresholdDegrees)
        {
            _outlierThresholdDegrees = outlierThresholdDegrees;
        }

        /// <summary>Clears all readings, e.g. when restarting a confirmation window.</summary>
        public void Reset()
        {
            _readings.Clear();
        }

        /// <summary>Records one reading with its source pixel. Near-zero headings are ignored.</summary>
        public void RecordReading(Vector2 dxDy, Vector2Int pixelLocation)
        {
            if (dxDy.sqrMagnitude < 1e-8f)
                return; // no meaningful direction

            _readings.Add(new HeadingReading(dxDy, pixelLocation));
        }

        /// <summary>Readings accumulated so far (before outlier rejection), for debug display.</summary>
        public int ReadingCount => _readings.Count;

        /// <summary>Pixel location of the most recently recorded reading, for fallback yaw correction. Null if no readings.</summary>
        public Vector2Int? LastRecordedPixelLocation =>
            _readings.Count > 0 ? _readings[_readings.Count - 1].PixelLocation : (Vector2Int?)null;

        /// <summary>Computes the final robust heading (see class remarks). Null if zero readings or all fail outlier rejection.</summary>
        public Vector2? ComputeFinalHeading(out int survivingCount, out int outlierCount)
        {
            survivingCount = 0;
            outlierCount = 0;

            if (_readings.Count == 0)
                return null;

            float referenceAngleDegrees = ComputeCircularMeanAngleDegrees();

            Vector2 sum = Vector2.zero;

            foreach (HeadingReading reading in _readings)
            {
                float readingAngleDegrees = Mathf.Atan2(reading.DxDy.y, reading.DxDy.x) * Mathf.Rad2Deg;
                float angularDistance = CircularDistanceDegrees(readingAngleDegrees, referenceAngleDegrees);

                if (angularDistance > _outlierThresholdDegrees)
                {
                    outlierCount++;
                    continue;
                }

                sum += reading.DxDy.normalized;
                survivingCount++;
            }

            if (survivingCount == 0)
                return null;

            return sum.normalized;
        }

        /// <summary>Circular mean direction of all readings -- a robust, wraparound-safe reference point for outlier rejection (not the final heading itself).</summary>
        private float ComputeCircularMeanAngleDegrees()
        {
            Vector2 sum = Vector2.zero;
            foreach (HeadingReading reading in _readings)
            {
                sum += reading.DxDy.normalized;
            }

            // degenerate case: readings cancel out exactly -- fall back to the first reading's angle
            if (sum.sqrMagnitude < 1e-8f)
            {
                return Mathf.Atan2(_readings[0].DxDy.y, _readings[0].DxDy.x) * Mathf.Rad2Deg;
            }

            return Mathf.Atan2(sum.y, sum.x) * Mathf.Rad2Deg;
        }

        /// <summary>Shortest angular distance between two angles in degrees, correctly handling +/-180 wraparound (e.g. distance(-179, 179) = 2, not 358).</summary>
        private static float CircularDistanceDegrees(float angleA, float angleB)
        {
            float diff = Mathf.Abs(angleA - angleB) % 360f;
            return diff > 180f ? 360f - diff : diff;
        }
    }
}