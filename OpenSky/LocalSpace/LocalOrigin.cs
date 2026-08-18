using System;

namespace PlaneTracker
{
    /// <summary>
    /// Tracks the origin (0,0,0 in local Unity space) as the user's current
    /// lat/lon/alt. Detects when the user has moved enough that plane
    /// local-space positions need recalculating. Does NOT poll
    /// LocationManager itself -- call Update(...) to refresh.
    /// </summary>
    [Serializable]
    public class LocalOrigin
    {
        /// <summary>Minimum combined movement (meters) before the origin counts as "changed". Avoids GPS jitter triggering constant recalculation.</summary>
        public float MovementThresholdMeters = 5f;

        public double Latitude { get; private set; }
        public double Longitude { get; private set; }

        /// <summary>Altitude in meters.</summary>
        public double Altitude { get; private set; }

        public bool HasOrigin { get; private set; }

        /// <summary>Updates the origin from a new reading. Returns true if it changed by more than MovementThresholdMeters (or this is the first set).</summary>
        public bool Update(double latitude, double longitude, double altitude)
        {
            if (!HasOrigin)
            {
                Latitude = latitude;
                Longitude = longitude;
                Altitude = altitude;
                HasOrigin = true;
                return true;
            }

            double distanceMoved = GeoMath.HorizontalDistanceMeters(Latitude, Longitude, latitude, longitude);
            double verticalMoved = Math.Abs(altitude - Altitude);

            bool moved = distanceMoved > MovementThresholdMeters || verticalMoved > MovementThresholdMeters;

            if (moved)
            {
                Latitude = latitude;
                Longitude = longitude;
                Altitude = altitude;
            }

            return moved;
        }
    }
}