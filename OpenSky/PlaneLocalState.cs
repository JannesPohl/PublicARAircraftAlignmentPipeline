using System;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>How PlaneLocalState's heading/velocity was derived, for reliability.</summary>
    public enum HeadingSource
    {
        /// <summary>Derived from two consecutive real position readings. Preferred when available.</summary>
        DerivedFromReadings,

        /// <summary>Derived from OpenSky's self-reported TrueTrack/Velocity/VerticalRate (only 1 reading available).</summary>
        ReportedByOpenSky,

        /// <summary>No heading could be derived from either source.</summary>
        Unavailable
    }

    /// <summary>A plane's position/motion in local Unity space, centered on LocalOrigin. Recomputed on origin change or fresh OpenSky data.</summary>
    [Serializable]
    public class PlaneLocalState
    {
        /// <summary>Position in local Unity meters, relative to LocalOrigin (X=east, Y=up, Z=north).</summary>
        public Vector3 Position;

        /// <summary>Unit direction of travel, or Vector3.zero if unavailable. Combine with SpeedMetersPerSecond, or use PredictPosition(...).</summary>
        public Vector3 HeadingDirection;

        /// <summary>Ground+vertical speed in m/s along HeadingDirection. Zero if HeadingSource is Unavailable.</summary>
        public float SpeedMetersPerSecond;

        /// <summary>How HeadingDirection/SpeedMetersPerSecond were derived.</summary>
        public HeadingSource HeadingSource;

        /// <summary>When this state was computed (device time, not an OpenSky timestamp).</summary>
        public DateTimeOffset ComputedAt;

        /// <summary>Origin Position was computed relative to, so staleness against a since-changed LocalOrigin can be detected.</summary>
        public double OriginLatitude;
        public double OriginLongitude;
        public double OriginAltitude;

        /// <summary>
        /// Predicts local-space position after moving along HeadingDirection
        /// for secondsAhead. Straight-line extrapolation only (no turns/
        /// acceleration) -- good for short lookaheads.
        /// </summary>
        public Vector3 PredictPosition(float secondsAhead)
        {
            if (HeadingSource == HeadingSource.Unavailable)
                return Position;

            return Position + HeadingDirection * (SpeedMetersPerSecond * secondsAhead);
        }
    }
}