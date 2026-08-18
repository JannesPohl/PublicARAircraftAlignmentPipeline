using System;
using System.Collections.Generic;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>
    /// Converts plane lat/lon/alt into local Unity space relative to a
    /// LocalOrigin, and derives heading/velocity per plane.
    ///
    /// Every pass rebuilds the plane's ENTIRE PositionHistory into
    /// LocalHistory (not just the latest point), so every entry stays
    /// consistent with the current origin after the user moves.
    ///
    /// Heading strategy (blended):
    ///   1. 2+ readings: derive heading+speed from the two most recent local points (real observed displacement).
    ///   2. 1 reading: fall back to OpenSky's TrueTrack/Velocity/VerticalRate.
    ///   3. Neither: HeadingSource.Unavailable, HeadingDirection = zero.
    ///
    /// Does not decide WHICH planes to convert -- caller supplies icao24s.
    /// </summary>
    public static class LocalPositionConverter
    {
        /// <summary>Converts given planes into local space, storing the result on each Plane's LocalState. Planes not found or lacking position data are skipped.</summary>
        /// <param name="icao24s">The set of planes to convert.</param>
        /// <param name="planesByIcao24">The full known-plane collection to look up icao24s in (e.g. PlaneManager.Instance.PlanesByIcao24).</param>
        /// <param name="origin">The current local-space origin.</param>
        public static void ConvertToLocalSpace(
            IEnumerable<string> icao24s,
            IReadOnlyDictionary<string, Plane> planesByIcao24,
            LocalOrigin origin)
        {
            if (icao24s == null || planesByIcao24 == null || origin == null || !origin.HasOrigin)
                return;

            foreach (string icao24 in icao24s)
            {
                if (string.IsNullOrEmpty(icao24))
                    continue;

                if (!planesByIcao24.TryGetValue(icao24, out Plane plane))
                    continue;

                PlaneLocalState state = Convert(plane, origin);
                if (state != null)
                {
                    plane.LocalState = state;
                }
            }
        }

        /// <summary>Computes local-space state for a single plane. Returns null if no usable position data. Also rebuilds plane.LocalHistory in full against the current origin.</summary>
        public static PlaneLocalState Convert(Plane plane, LocalOrigin origin)
        {
            if (plane == null || origin == null || !origin.HasOrigin)
                return null;

            IReadOnlyList<PositionReading> rawReadings = plane.PositionHistory.Readings;
            if (rawReadings.Count == 0)
                return null; // no position data ever recorded for this plane

            // convert the entire history in one pass so every entry is consistent with the current origin
            var convertedReadings = new List<LocalPositionReading>(rawReadings.Count);
            foreach (PositionReading reading in rawReadings)
            {
                (double x, double y, double z) local = GeoMath.ToLocalMeters(
                    reading.Latitude, reading.Longitude, reading.Altitude,
                    origin.Latitude, origin.Longitude, origin.Altitude);

                Vector3 position = new Vector3((float)local.x, (float)local.y, (float)local.z);
                convertedReadings.Add(new LocalPositionReading(position, reading.Timestamp));
            }

            plane.LocalHistory.ReplaceAll(convertedReadings);

            var state = new PlaneLocalState
            {
                ComputedAt = DateTimeOffset.UtcNow,
                OriginLatitude = origin.Latitude,
                OriginLongitude = origin.Longitude,
                OriginAltitude = origin.Altitude,
                Position = convertedReadings[convertedReadings.Count - 1].Position
            };

            ApplyHeading(state, plane, origin);

            return state;
        }

        private static void ApplyHeading(PlaneLocalState state, Plane plane, LocalOrigin origin)
        {
            IReadOnlyList<LocalPositionReading> localReadings = plane.LocalHistory.Readings;

            // strategy 1: derive from two consecutive real readings
            if (localReadings.Count >= 2)
            {
                LocalPositionReading previous = localReadings[localReadings.Count - 2];
                LocalPositionReading latest = localReadings[localReadings.Count - 1];

                double elapsedSeconds = (latest.Timestamp - previous.Timestamp).TotalSeconds;

                // guard against zero/negative/absurd delta -- fall through to strategy 2
                if (elapsedSeconds > 0.001)
                {
                    Vector3 displacement = latest.Position - previous.Position;
                    float distance = displacement.magnitude;

                    // guard against near-identical readings (can't normalize a zero vector)
                    if (distance > 0.01f)
                    {
                        state.HeadingDirection = displacement / distance;
                        state.SpeedMetersPerSecond = (float)(distance / elapsedSeconds);
                        state.HeadingSource = HeadingSource.DerivedFromReadings;
                        return;
                    }
                }
            }

            // strategy 2: fall back to OpenSky's reported track/velocity/vrate
            OpenSkyData d = plane.OpenSky;
            if (d.TrueTrack.HasValue && d.Velocity.HasValue)
            {
                // TrueTrack: degrees clockwise from north. Convert to our X(east)/Z(north) convention.
                double trackRad = d.TrueTrack.Value * Math.PI / 180.0;
                float north = (float)Math.Cos(trackRad);
                float east = (float)Math.Sin(trackRad);

                float verticalRate = d.VerticalRate ?? 0f; // m/s, positive = climbing

                Vector3 direction = new Vector3(east, 0f, north);
                float horizontalSpeed = d.Velocity.Value;

                // combine horizontal velocity and vertical rate, then re-derive direction/speed
                Vector3 velocityVector = direction * horizontalSpeed + Vector3.up * verticalRate;
                float speed = velocityVector.magnitude;

                if (speed > 0.01f)
                {
                    state.HeadingDirection = velocityVector / speed;
                    state.SpeedMetersPerSecond = speed;
                    state.HeadingSource = HeadingSource.ReportedByOpenSky;
                    return;
                }
            }

            // strategy 3: nothing usable
            state.HeadingDirection = Vector3.zero;
            state.SpeedMetersPerSecond = 0f;
            state.HeadingSource = HeadingSource.Unavailable;
        }
    }
}