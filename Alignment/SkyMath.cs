using UnityEngine;

namespace PlaneTracker
{
    /// <summary>
    /// Math for comparing a plane's true 3D state against what an observer
    /// at the origin perceives -- used to match CV detections (2D, camera
    /// view) against OpenSky-tracked planes (3D, known local-space position/heading).
    /// </summary>
    public static class SkyMath
    {
        /// <summary>
        /// Elevation angle above horizon in degrees, for a local-space
        /// direction (Y=up). -90 (down) to +90 (up), 0=horizon.
        /// Rotation-invariant under yaw, which is why elevation works as
        /// the first matching criterion despite the AR session's yaw being uncorrected.
        /// </summary>
        public static float ElevationDegrees(Vector3 direction)
        {
            if (direction.sqrMagnitude < 1e-8f)
                return 0f;

            Vector3 normalized = direction.normalized;

            // asin of Y (normalized, so Y is exactly sin of elevation angle)
            return Mathf.Asin(Mathf.Clamp(normalized.y, -1f, 1f)) * Mathf.Rad2Deg;
        }

        /// <summary>
        /// Projects a plane's true 3D heading into the 2D "apparent heading"
        /// an observer would see (analogous to Stage 2's (dx,dy) image-plane
        /// output). This builds the observer's local view-plane basis and projects onto it.
        /// Returned vector: X=apparent right, Y=apparent up, NOT normalized
        /// (magnitude reflects apparent angular motion, comparable in scale
        /// to Stage 2's dx/dy but not calibrated to identical units).
        /// </summary>
        /// <param name="observerToPlaneDirection">Direction from the observer to the airplane (line of sight).</param>
        /// <param name="planeHeadingDirection">The plane's true 3D heading direction (unit vector).</param>
        public static Vector2 ApparentHeading2D(Vector3 observerToPlaneDirection, Vector3 planeHeadingDirection)
        {
            Vector3 lineOfSight = observerToPlaneDirection.normalized;

            // local view-plane basis perpendicular to line of sight, like a camera looking down it
            Vector3 worldUp = Vector3.up;
            Vector3 screenRight = Vector3.Cross(worldUp, lineOfSight);
            if (screenRight.sqrMagnitude < 1e-6f)
            {
                // line of sight is near-vertical -- fall back to world-forward for a valid basis
                screenRight = Vector3.Cross(Vector3.forward, lineOfSight);
            }
            screenRight.Normalize();

            Vector3 screenUp = Vector3.Cross(lineOfSight, screenRight).normalized;

            // project heading onto the view-plane basis: motion along lineOfSight contributes nothing
            float apparentX = Vector3.Dot(planeHeadingDirection, screenRight);
            float apparentY = Vector3.Dot(planeHeadingDirection, screenUp);

            return new Vector2(apparentX, apparentY);
        }

        /// <summary>
        /// Compares a CV-detected heading (Stage 2's (dx,dy), +y down) against
        /// a candidate plane's apparent heading (ApparentHeading2D, +y up) via
        /// cosine similarity, [-1,1] (direction only -- Stage 2's magnitude has
        /// no calibrated physical units). Higher is better; pick the highest
        /// score among altitude-tied candidates.
        /// </summary>
        public static float ApparentHeadingSimilarity(Vector2 stage2DxDy, Vector2 candidateApparentHeading)
        {
            if (stage2DxDy.sqrMagnitude < 1e-8f || candidateApparentHeading.sqrMagnitude < 1e-8f)
                return 0f; // no meaningful direction -- neutral, not a match or mismatch

            // flip Stage 2's Y from image-space (+y down) to world convention (+y up)
            Vector2 stage2InWorldConvention = new Vector2(stage2DxDy.x, -stage2DxDy.y);

            return Vector2.Dot(stage2InWorldConvention.normalized, candidateApparentHeading.normalized);
        }

        /// <summary>
        /// A plane's APPARENT angular speed across the sky (deg/s) as seen
        /// by the observer -- not its true 3D linear speed. omega = v_t / d
        /// where v_t is the tangential (perpendicular to line-of-sight)
        /// speed component; motion straight toward/away contributes zero.
        /// v_t comes from ApparentHeading2D's projection magnitude (sin of
        /// the angle between heading and line of sight) times true speed.
        /// </summary>
        /// <param name="observerToPlaneDirection">Direction from the observer to the plane (line of sight).</param>
        /// <param name="planeHeadingDirection">The plane's true 3D heading direction (unit vector).</param>
        /// <param name="speedMetersPerSecond">The plane's true linear speed.</param>
        /// <param name="distanceMeters">Distance from observer to plane, in meters.</param>
        public static float AngularSpeedDegreesPerSecond(
            Vector3 observerToPlaneDirection, Vector3 planeHeadingDirection,
            float speedMetersPerSecond, float distanceMeters)
        {
            if (distanceMeters < 1f)
                return 0f; // degenerate -- avoid divide-by-near-zero

            Vector2 apparentUnitProjection = ApparentHeading2D(observerToPlaneDirection, planeHeadingDirection);
            float tangentialFraction = apparentUnitProjection.magnitude; // sin(angle), in [0,1]

            float tangentialSpeedMetersPerSecond = tangentialFraction * speedMetersPerSecond;
            float angularSpeedRadPerSecond = tangentialSpeedMetersPerSecond / distanceMeters;

            return angularSpeedRadPerSecond * Mathf.Rad2Deg;
        }

        /// <summary>Maps a compass heading (0-360, 0=north, 90=east) to one of 8 direction abbreviations, 45-degree sectors centered on each.</summary>
        public static string CompassDirectionName(float degrees)
        {
            string[] directions = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };
            float normalized = ((degrees % 360f) + 360f) % 360f; // handle negative input safely
            int index = Mathf.RoundToInt(normalized / 45f) % 8;
            return directions[index];
        }
    }
}