using System.Collections.Generic;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>Result of successfully matching one CV detection to one OpenSky plane.</summary>
    public readonly struct AlignmentMatch
    {
        public readonly CvDetection Detection;
        public readonly Plane MatchedPlane;

        /// <summary>Yaw rotation (degrees) to ADD to the camera offset's current yaw to align the detection with the matched plane's true direction. Positive = clockwise from above (Unity's Euler-Y convention).</summary>
        public readonly float YawCorrectionDegrees;

        public AlignmentMatch(CvDetection detection, Plane matchedPlane, float yawCorrectionDegrees)
        {
            Detection = detection;
            MatchedPlane = matchedPlane;
            YawCorrectionDegrees = yawCorrectionDegrees;
        }
    }

    /// <summary>How a CV match was resolved -- mirrors GazeMatchMethod's pattern (which regime/criterion produced the match).</summary>
    public enum CvMatchMethod
    {
        /// <summary>No match this attempt.</summary>
        None,

        /// <summary>Regime 1 (overhead): pure heading-error comparison across all candidates, no altitude filtering.</summary>
        HeadingOnly,

        /// <summary>Regime 2 (mid-altitude): candidates filtered by heading-error threshold, lowest-altitude-error survivor wins.</summary>
        HeadingFilteredThenAltitude,

        /// <summary>Regime 3 (near-horizon): altitude alone was unambiguous (one candidate within tolerance).</summary>
        AltitudeAlone,

        /// <summary>Regime 3 (near-horizon): multiple candidates within tolerance -- heading similarity broke the tie.</summary>
        AltitudeThenHeading
    }

    /// <summary>Full diagnostic record of how one CV detection was (or wasn't) matched -- covers all outcomes, unlike AlignmentMatch which is the successful-only case.</summary>
    public readonly struct DetectionMatchDiagnostics
    {
        public readonly CvDetection Detection;

        /// <summary>Elevation angle (degrees) of the detection itself.</summary>
        public readonly float DetectionElevationDegrees;

        /// <summary>Which regime's logic evaluated this detection.</summary>
        public readonly string Regime; // "Overhead" / "Mid-Altitude" / "Near-Horizon"

        /// <summary>How the match was ultimately resolved (or None).</summary>
        public readonly CvMatchMethod Method;

        /// <summary>How many candidates were considered at the step that determined the outcome (regime-dependent meaning).</summary>
        public readonly int CandidateCount;

        /// <summary>The final matched plane, if any.</summary>
        public readonly Plane MatchedPlane;

        /// <summary>Yaw correction in degrees, only meaningful if MatchedPlane is not null.</summary>
        public readonly float YawCorrectionDegrees;

        public DetectionMatchDiagnostics(
            CvDetection detection, float detectionElevationDegrees, string regime,
            CvMatchMethod method, int candidateCount, Plane matchedPlane, float yawCorrectionDegrees)
        {
            Detection = detection;
            DetectionElevationDegrees = detectionElevationDegrees;
            Regime = regime;
            Method = method;
            CandidateCount = candidateCount;
            MatchedPlane = matchedPlane;
            YawCorrectionDegrees = yawCorrectionDegrees;
        }
    }

    /// <summary>
    /// Matches CV detections (2D, in the AR session's current, possibly
    /// yaw-misaligned frame) against OpenSky-tracked planes (3D, true-
    /// world-aligned), to determine the AR session's true-north drift.
    ///
    /// THREE ALTITUDE REGIMES (dispatch on the DETECTION's own elevation,
    /// not camera pitch, since the peak may not be at screen-center):
    ///
    ///   REGIME 1 -- OVERHEAD (above cvOverheadThresholdDegrees, default
    ///   60): pure heading-based matching, no altitude filtering (altitude
    ///   is unreliable near zenith). Every candidate is compared by
    ///   apparent-heading similarity; lowest error wins.
    ///
    ///   REGIME 2 -- MID-ALTITUDE (30-60 by default): candidates first
    ///   filtered to heading error below cvMidAltitudeHeadingThresholdDegrees
    ///   (heading gates, doesn't pick the winner); among survivors, lowest
    ///   altitude error wins.
    ///
    ///   REGIME 3 -- NEAR-HORIZON (below cvNearHorizonThresholdDegrees,
    ///   default 30): altitude-first -- filter by elevation tolerance; one
    ///   survivor wins outright, multiple break the tie via apparent-
    ///   heading similarity. Uses a TIGHTER tolerance than gaze-based's
    ///   near-horizon regime (separate cvNearHorizon* tunables), since
    ///   CV-detected altitude is far more precise than gaze-derived.
    ///
    /// YAW CORRECTION (universal, see ComputeYawCorrectionDegrees): the ray
    /// toward the detected peak is aligned to the matched plane's true
    /// predicted position -- depends only on which plane matched, not which regime matched it.
    /// </summary>
    public static class AlignmentMatcher
    {
        /// <summary>Matches each detection against candidate planes, returning full diagnostics for every detection (including failures).</summary>
        /// <param name="detections">CV detections from this pass.</param>
        /// <param name="candidatePlanes">OpenSky planes to match against, already filtered to "relevant" by the caller.</param>
        /// <param name="overheadThresholdDegrees">Detection elevation above which Regime 1 (heading-only) applies.</param>
        /// <param name="nearHorizonThresholdDegrees">Detection elevation below which Regime 3 (altitude-first) applies. Between this and overheadThresholdDegrees is Regime 2.</param>
        /// <param name="midAltitudeHeadingThresholdDegrees">Regime 2's heading-error gate.</param>
        /// <param name="regime2AssumedPositionErrorMeters">Regime 2's altitude-tie-break tolerance inputs.</param>
        /// <param name="regime2MinToleranceDegrees">Regime 2's altitude-tie-break tolerance inputs.</param>
        /// <param name="regime2MaxToleranceDegrees">Regime 2's altitude-tie-break tolerance inputs.</param>
        /// <param name="regime3AssumedPositionErrorMeters">Regime 3's (tighter) altitude tolerance inputs.</param>
        /// <param name="regime3MinToleranceDegrees">Regime 3's (tighter) altitude tolerance inputs.</param>
        /// <param name="regime3MaxToleranceDegrees">Regime 3's (tighter) altitude tolerance inputs.</param>
        public static List<DetectionMatchDiagnostics> MatchWithDiagnostics(
            IReadOnlyList<CvDetection> detections,
            IReadOnlyList<Plane> candidatePlanes,
            float overheadThresholdDegrees,
            float nearHorizonThresholdDegrees,
            float midAltitudeHeadingThresholdDegrees,
            float regime2AssumedPositionErrorMeters,
            float regime2MinToleranceDegrees,
            float regime2MaxToleranceDegrees,
            float regime3AssumedPositionErrorMeters,
            float regime3MinToleranceDegrees,
            float regime3MaxToleranceDegrees)
        {
            var results = new List<DetectionMatchDiagnostics>();

            foreach (CvDetection detection in detections)
            {
                results.Add(MatchSingleDetection(
                    detection, candidatePlanes,
                    overheadThresholdDegrees, nearHorizonThresholdDegrees, midAltitudeHeadingThresholdDegrees,
                    regime2AssumedPositionErrorMeters, regime2MinToleranceDegrees, regime2MaxToleranceDegrees,
                    regime3AssumedPositionErrorMeters, regime3MinToleranceDegrees, regime3MaxToleranceDegrees));
            }

            return results;
        }

        /// <summary>Same matching as MatchWithDiagnostics, but returns only successful AlignmentMatch results (for callers that don't need the full diagnostic breakdown).</summary>
        public static List<AlignmentMatch> Match(
            IReadOnlyList<CvDetection> detections,
            IReadOnlyList<Plane> candidatePlanes,
            float overheadThresholdDegrees,
            float nearHorizonThresholdDegrees,
            float midAltitudeHeadingThresholdDegrees,
            float regime2AssumedPositionErrorMeters,
            float regime2MinToleranceDegrees,
            float regime2MaxToleranceDegrees,
            float regime3AssumedPositionErrorMeters,
            float regime3MinToleranceDegrees,
            float regime3MaxToleranceDegrees)
        {
            List<DetectionMatchDiagnostics> diagnostics = MatchWithDiagnostics(
                detections, candidatePlanes,
                overheadThresholdDegrees, nearHorizonThresholdDegrees, midAltitudeHeadingThresholdDegrees,
                regime2AssumedPositionErrorMeters, regime2MinToleranceDegrees, regime2MaxToleranceDegrees,
                regime3AssumedPositionErrorMeters, regime3MinToleranceDegrees, regime3MaxToleranceDegrees);

            var results = new List<AlignmentMatch>();
            foreach (DetectionMatchDiagnostics diag in diagnostics)
            {
                if (diag.MatchedPlane != null)
                {
                    results.Add(new AlignmentMatch(diag.Detection, diag.MatchedPlane, diag.YawCorrectionDegrees));
                }
            }
            return results;
        }

        private static DetectionMatchDiagnostics MatchSingleDetection(
            CvDetection detection,
            IReadOnlyList<Plane> candidatePlanes,
            float overheadThresholdDegrees,
            float nearHorizonThresholdDegrees,
            float midAltitudeHeadingThresholdDegrees,
            float regime2AssumedPositionErrorMeters,
            float regime2MinToleranceDegrees,
            float regime2MaxToleranceDegrees,
            float regime3AssumedPositionErrorMeters,
            float regime3MinToleranceDegrees,
            float regime3MaxToleranceDegrees)
        {
            float detectionElevation = SkyMath.ElevationDegrees(detection.WorldDirection);

            if (detectionElevation > overheadThresholdDegrees)
            {
                return MatchOverhead(detection, detectionElevation, candidatePlanes);
            }

            if (detectionElevation < nearHorizonThresholdDegrees)
            {
                return MatchNearHorizon(
                    detection, detectionElevation, candidatePlanes,
                    regime3AssumedPositionErrorMeters, regime3MinToleranceDegrees, regime3MaxToleranceDegrees);
            }

            return MatchMidAltitude(
                detection, detectionElevation, candidatePlanes, midAltitudeHeadingThresholdDegrees,
                regime2AssumedPositionErrorMeters, regime2MinToleranceDegrees, regime2MaxToleranceDegrees);
        }

        /// <summary>REGIME 1: pure heading-error comparison across all candidates, no altitude filtering. Lowest error wins. CandidateCount is how many had a usable heading.</summary>
        private static DetectionMatchDiagnostics MatchOverhead(
            CvDetection detection, float detectionElevation, IReadOnlyList<Plane> candidatePlanes)
        {
            Plane best = null;
            float bestSimilarity = float.NegativeInfinity;
            int usableCandidateCount = 0;

            foreach (Plane plane in candidatePlanes)
            {
                if (plane.LocalState == null || plane.LocalState.HeadingSource == HeadingSource.Unavailable)
                    continue; // can't compare apparent heading without a real heading vector

                usableCandidateCount++;

                Vector2 apparentHeading = SkyMath.ApparentHeading2D(
                    plane.GetPredictedPosition(), plane.LocalState.HeadingDirection);

                float similarity = SkyMath.ApparentHeadingSimilarity(detection.Stage2DxDy, apparentHeading);

                if (similarity > bestSimilarity)
                {
                    bestSimilarity = similarity;
                    best = plane;
                }
            }

            if (best == null)
            {
                return new DetectionMatchDiagnostics(
                    detection, detectionElevation, "Overhead", CvMatchMethod.None, usableCandidateCount, null, 0f);
            }

            float yaw = ComputeYawCorrectionDegrees(detection.WorldDirection, best);
            return new DetectionMatchDiagnostics(
                detection, detectionElevation, "Overhead", CvMatchMethod.HeadingOnly, usableCandidateCount, best, yaw);
        }

        /// <summary>REGIME 2: candidates filtered to heading error below headingThresholdDegrees (a gate, not the winner criterion); among survivors, lowest altitude error wins. CandidateCount is how many survived the gate.</summary>
        private static DetectionMatchDiagnostics MatchMidAltitude(
            CvDetection detection, float detectionElevation, IReadOnlyList<Plane> candidatePlanes,
            float headingThresholdDegrees,
            float assumedPositionErrorMeters, float minToleranceDegrees, float maxToleranceDegrees)
        {
            var headingFilteredCandidates = new List<Plane>();

            foreach (Plane plane in candidatePlanes)
            {
                if (plane.LocalState == null || plane.LocalState.HeadingSource == HeadingSource.Unavailable)
                    continue;

                Vector2 apparentHeading = SkyMath.ApparentHeading2D(
                    plane.GetPredictedPosition(), plane.LocalState.HeadingDirection);

                float similarity = SkyMath.ApparentHeadingSimilarity(detection.Stage2DxDy, apparentHeading);
                float headingErrorDegrees = Mathf.Acos(Mathf.Clamp(similarity, -1f, 1f)) * Mathf.Rad2Deg;

                if (headingErrorDegrees <= headingThresholdDegrees)
                {
                    headingFilteredCandidates.Add(plane);
                }
            }

            if (headingFilteredCandidates.Count == 0)
            {
                return new DetectionMatchDiagnostics(
                    detection, detectionElevation, "Mid-Altitude", CvMatchMethod.None, 0, null, 0f);
            }

            Plane best = null;
            float bestAltitudeError = float.PositiveInfinity;

            foreach (Plane plane in headingFilteredCandidates)
            {
                Vector3 predictedPosition = plane.GetPredictedPosition();
                float distanceMeters = predictedPosition.magnitude;
                if (distanceMeters < 1f)
                    continue;

                float planeElevation = SkyMath.ElevationDegrees(predictedPosition);
                float altitudeError = Mathf.Abs(planeElevation - detectionElevation);

                if (altitudeError < bestAltitudeError)
                {
                    bestAltitudeError = altitudeError;
                    best = plane;
                }
            }

            if (best == null)
            {
                return new DetectionMatchDiagnostics(
                    detection, detectionElevation, "Mid-Altitude", CvMatchMethod.None,
                    headingFilteredCandidates.Count, null, 0f);
            }

            float yaw = ComputeYawCorrectionDegrees(detection.WorldDirection, best);
            return new DetectionMatchDiagnostics(
                detection, detectionElevation, "Mid-Altitude", CvMatchMethod.HeadingFilteredThenAltitude,
                headingFilteredCandidates.Count, best, yaw);
        }

        /// <summary>REGIME 3: altitude-first matching with a tighter tolerance than gaze-based's near-horizon regime. Falls through to apparent-heading tie-break if multiple candidates survive.</summary>
        private static DetectionMatchDiagnostics MatchNearHorizon(
            CvDetection detection, float detectionElevation, IReadOnlyList<Plane> candidatePlanes,
            float assumedPositionErrorMeters, float minToleranceDegrees, float maxToleranceDegrees)
        {
            var altitudeCandidates = new List<Plane>();

            foreach (Plane plane in candidatePlanes)
            {
                if (plane.LocalState == null)
                    continue;

                Vector3 predictedPosition = plane.GetPredictedPosition();
                float distanceMeters = predictedPosition.magnitude;
                if (distanceMeters < 1f)
                    continue;

                float planeElevation = SkyMath.ElevationDegrees(predictedPosition);

                float toleranceDegrees = ComputeElevationToleranceDegrees(
                    distanceMeters, assumedPositionErrorMeters, minToleranceDegrees, maxToleranceDegrees);

                if (Mathf.Abs(planeElevation - detectionElevation) <= toleranceDegrees)
                {
                    altitudeCandidates.Add(plane);
                }
            }

            if (altitudeCandidates.Count == 0)
            {
                return new DetectionMatchDiagnostics(
                    detection, detectionElevation, "Near-Horizon", CvMatchMethod.None, 0, null, 0f);
            }

            if (altitudeCandidates.Count == 1)
            {
                Plane matched = altitudeCandidates[0];
                float yaw = ComputeYawCorrectionDegrees(detection.WorldDirection, matched);
                return new DetectionMatchDiagnostics(
                    detection, detectionElevation, "Near-Horizon", CvMatchMethod.AltitudeAlone, 1, matched, yaw);
            }

            Plane best = PickBestByApparentHeading(detection, altitudeCandidates);
            float bestYaw = best != null ? ComputeYawCorrectionDegrees(detection.WorldDirection, best) : 0f;

            return new DetectionMatchDiagnostics(
                detection, detectionElevation, "Near-Horizon", CvMatchMethod.AltitudeThenHeading,
                altitudeCandidates.Count, best, bestYaw);
        }

        private static Plane PickBestByApparentHeading(CvDetection detection, List<Plane> candidates)
        {
            Plane best = null;
            float bestSimilarity = float.NegativeInfinity;

            foreach (Plane plane in candidates)
            {
                if (plane.LocalState == null || plane.LocalState.HeadingSource == HeadingSource.Unavailable)
                    continue; // can't compare apparent heading without a real heading vector

                Vector2 apparentHeading = SkyMath.ApparentHeading2D(
                    plane.GetPredictedPosition(), plane.LocalState.HeadingDirection);

                float similarity = SkyMath.ApparentHeadingSimilarity(detection.Stage2DxDy, apparentHeading);

                if (similarity > bestSimilarity)
                {
                    bestSimilarity = similarity;
                    best = plane;
                }
            }

            return best;
        }

        /// <summary>
        /// Elevation tolerance for a plane at the given distance, derived
        /// from a fixed assumed position error (toleranceDegrees ~=
        /// atan(errorMeters/distanceMeters)), clamped to [min, max].
        /// Engineering starting points, not calibrated constants.
        /// </summary>
        private static float ComputeElevationToleranceDegrees(
            float distanceMeters, float assumedPositionErrorMeters,
            float minToleranceDegrees, float maxToleranceDegrees)
        {
            float raw = Mathf.Atan(assumedPositionErrorMeters / distanceMeters) * Mathf.Rad2Deg;
            return Mathf.Clamp(raw, minToleranceDegrees, maxToleranceDegrees);
        }

        /// <summary>
        /// Horizontal-only (yaw) rotation to align the detection's world
        /// direction with the matched plane's true direction. Pitch/roll
        /// ignored -- AR drift is a pure yaw error since gravity-aligned
        /// sensors keep pitch/roll accurate. Universal across all 3
        /// regimes -- depends only on which plane matched.
        /// </summary>
        private static float ComputeYawCorrectionDegrees(Vector3 detectionDirection, Plane matchedPlane)
        {
            // predicted (extrapolated) position, not the stale snapshot -- this is
            // THE fix for the overshoot bug: using the snapshot made corrections lag behind a moving plane
            Vector3 predictedPosition = matchedPlane.GetPredictedPosition();

            // flatten onto the horizontal (XZ) plane -- only horizontal angular difference matters
            Vector3 detectionFlat = new Vector3(detectionDirection.x, 0f, detectionDirection.z);
            Vector3 trueFlat = new Vector3(predictedPosition.x, 0f, predictedPosition.z);

            if (detectionFlat.sqrMagnitude < 1e-8f || trueFlat.sqrMagnitude < 1e-8f)
                return 0f; // directly overhead or degenerate -- no reliable bearing

            // SignedAngle gives the rotation from detectionFlat to trueFlat around world-up
            return Vector3.SignedAngle(detectionFlat, trueFlat, Vector3.up);
        }
    }
}