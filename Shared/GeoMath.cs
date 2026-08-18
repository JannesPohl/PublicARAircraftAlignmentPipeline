using System;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>Lat/lon bounding box in OpenSky's "All State Vectors" format (lamin/lomin/lamax/lomax).</summary>
    public struct GeoBoundingBox
    {
        public double LatMin;
        public double LonMin;
        public double LatMax;
        public double LonMax;
    }

    /// <summary>Conversion helpers between real-world distances and lat/lon degrees. Spherical-Earth approximation, accurate enough for aircraft tracking.</summary>
    public static class GeoMath
    {
        /// <summary>Mean Earth radius in meters (WGS-84 mean radius).</summary>
        public const double EarthRadiusMeters = 6371000.0;

        /// <summary>Builds a bounding box centered on (centerLat, centerLon), approximately widthMeters x heightMeters.</summary>
        /// <param name="centerLat">Center latitude in decimal degrees.</param>
        /// <param name="centerLon">Center longitude in decimal degrees.</param>
        /// <param name="widthMeters">Desired east-west span, in meters.</param>
        /// <param name="heightMeters">Desired north-south span, in meters.</param>
        public static GeoBoundingBox CreateBoundingBox(
            double centerLat, double centerLon, float widthMeters, float heightMeters)
        {
            double metersPerDegreeLat = (Math.PI / 180.0) * EarthRadiusMeters;

            double latRad = centerLat * Math.PI / 180.0;
            double metersPerDegreeLon = metersPerDegreeLat * Math.Cos(latRad);

            // guard against blow-up near the poles
            const double minMetersPerDegreeLon = 1.0;
            if (metersPerDegreeLon < minMetersPerDegreeLon)
                metersPerDegreeLon = minMetersPerDegreeLon;

            double halfHeightDeg = (heightMeters / 2.0) / metersPerDegreeLat;
            double halfWidthDeg = (widthMeters / 2.0) / metersPerDegreeLon;

            var box = new GeoBoundingBox
            {
                LatMin = centerLat - halfHeightDeg,
                LatMax = centerLat + halfHeightDeg,
                LonMin = centerLon - halfWidthDeg,
                LonMax = centerLon + halfWidthDeg
            };

            // longitude intentionally left unclamped (no antimeridian handling)
            box.LatMin = Math.Max(box.LatMin, -90.0);
            box.LatMax = Math.Min(box.LatMax, 90.0);

            return box;
        }

        /// <summary>Great-circle (haversine) distance between two lat/lon points, in meters.</summary>
        public static double HorizontalDistanceMeters(double lat1, double lon1, double lat2, double lon2)
        {
            double lat1Rad = lat1 * Math.PI / 180.0;
            double lat2Rad = lat2 * Math.PI / 180.0;
            double deltaLatRad = (lat2 - lat1) * Math.PI / 180.0;
            double deltaLonRad = (lon2 - lon1) * Math.PI / 180.0;

            double a = Math.Sin(deltaLatRad / 2) * Math.Sin(deltaLatRad / 2) +
                       Math.Cos(lat1Rad) * Math.Cos(lat2Rad) *
                       Math.Sin(deltaLonRad / 2) * Math.Sin(deltaLonRad / 2);
            double c = 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));

            return EarthRadiusMeters * c;
        }

        /// <summary>
        /// Converts lat/lon/altitude into local meters relative to an origin
        /// (flat tangent-plane approximation). Accurate to ~1-2m at 100km
        /// range; not suitable for hundreds of km+.
        /// Returns Unity Y-up axes directly: X=east, Y=up, Z=north.
        /// </summary>
        public static (double x, double y, double z) ToLocalMeters(
            double lat, double lon, double altitude,
            double originLat, double originLon, double originAltitude)
        {
            double metersPerDegreeLat = (Math.PI / 180.0) * EarthRadiusMeters;

            double originLatRad = originLat * Math.PI / 180.0;
            double metersPerDegreeLon = metersPerDegreeLat * Math.Cos(originLatRad);

            double x = (lon - originLon) * metersPerDegreeLon;  // east-west
            double z = (lat - originLat) * metersPerDegreeLat;  // north-south
            double y = altitude - originAltitude;               // up

            return (x, y, z);
        }
    }
}