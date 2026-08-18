using UnityEngine;

namespace PlaneTracker
{
    /// <summary>
    /// Converts WGS-84 geodetic coordinates into local Unity-space position
    /// relative to an origin (geodetic -> ECEF -> local ENU -> Vector3).
    /// Uses the full WGS-84 ellipsoid (unlike GeoMath's spherical
    /// approximation), so larger spans and altitude differences stay accurate.
    /// </summary>
    public static class GeoToUnityConverter
    {
        private const double EquatorialRadius = 6378137.0;           // meters (semi-major axis, a)
        private const double Flattening = 1.0 / 298.257223563;       // f
        private const double EccentricitySquared = Flattening * (2.0 - Flattening); // e^2

        /// <summary>Converts a WGS-84 lat/lon/alt point into a Unity-space position relative to origin (Vector3.zero).</summary>
        /// <param name="originLatDeg">Origin latitude in decimal degrees.</param>
        /// <param name="originLonDeg">Origin longitude in decimal degrees.</param>
        /// <param name="originAltMeters">Origin altitude in meters (WGS-84 ellipsoidal height).</param>
        /// <param name="targetLatDeg">Target latitude in decimal degrees.</param>
        /// <param name="targetLonDeg">Target longitude in decimal degrees.</param>
        /// <param name="targetAltMeters">Target altitude in meters (WGS-84 ellipsoidal height).</param>
        /// <returns>Position in Unity meters relative to origin: X=east, Y=up, Z=north.</returns>
        public static Vector3 GeodeticToUnity(
            double originLatDeg, double originLonDeg, double originAltMeters,
            double targetLatDeg, double targetLonDeg, double targetAltMeters)
        {
            (double ox, double oy, double oz) = GeodeticToEcef(originLatDeg, originLonDeg, originAltMeters);
            (double tx, double ty, double tz) = GeodeticToEcef(targetLatDeg, targetLonDeg, targetAltMeters);

            double dx = tx - ox;
            double dy = ty - oy;
            double dz = tz - oz;

            double latRad = originLatDeg * Mathd.Deg2Rad;
            double lonRad = originLonDeg * Mathd.Deg2Rad;

            double sinLat = System.Math.Sin(latRad);
            double cosLat = System.Math.Cos(latRad);
            double sinLon = System.Math.Sin(lonRad);
            double cosLon = System.Math.Cos(lonRad);

            // ECEF delta -> local ENU
            double east = -sinLon * dx + cosLon * dy;
            double north = -sinLat * cosLon * dx - sinLat * sinLon * dy + cosLat * dz;
            double up = cosLat * cosLon * dx + cosLat * sinLon * dy + sinLat * dz;

            return new Vector3((float)east, (float)up, (float)north);
        }

        /// <summary>Converts WGS-84 geodetic coordinates to ECEF Cartesian coordinates, in meters.</summary>
        private static (double x, double y, double z) GeodeticToEcef(
            double latDeg, double lonDeg, double altMeters)
        {
            double latRad = latDeg * Mathd.Deg2Rad;
            double lonRad = lonDeg * Mathd.Deg2Rad;

            double sinLat = System.Math.Sin(latRad);
            double cosLat = System.Math.Cos(latRad);
            double sinLon = System.Math.Sin(lonRad);
            double cosLon = System.Math.Cos(lonRad);

            // Radius of curvature in the prime vertical
            double n = EquatorialRadius / System.Math.Sqrt(1.0 - EccentricitySquared * sinLat * sinLat);

            double x = (n + altMeters) * cosLat * cosLon;
            double y = (n + altMeters) * cosLat * sinLon;
            double z = (n * (1.0 - EccentricitySquared) + altMeters) * sinLat;

            return (x, y, z);
        }

        /// <summary>Minimal stand-in for Deg2Rad in double precision (UnityEngine.Mathf is float-only).</summary>
        private static class Mathd
        {
            public const double Deg2Rad = System.Math.PI / 180.0;
        }
    }
}