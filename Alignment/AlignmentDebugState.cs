using System;
using System.Collections.Generic;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>A candidate plane's elevation at pass time, for debug display, captured regardless of whether it matched anything.</summary>
    public readonly struct CandidatePlaneDebugInfo
    {
        public readonly string Icao24;
        public readonly string Callsign;
        public readonly float ElevationDegrees;

        public CandidatePlaneDebugInfo(string icao24, string callsign, float elevationDegrees)
        {
            Icao24 = icao24;
            Callsign = callsign;
            ElevationDegrees = elevationDegrees;
        }
    }

    /// <summary>Full snapshot of one AlignmentPipeline pass, for AlignmentDebugDisplay. Overwritten each pass (latest-only, no history).</summary>
    public class AlignmentDebugState
    {
        /// <summary>Whether camera pitch allowed the pipeline to run this pass (false if below horizon).</summary>
        public bool PipelineRanThisPass;

        /// <summary>Camera pitch in degrees at the time of this pass.</summary>
        public float CameraPitchDegrees;

        /// <summary>True if at least one CV detection occurred this pass (wide or narrow-retry).</summary>
        public bool AnyDetectionOccurred;

        /// <summary>Elevation of every candidate plane this pass, regardless of detection.</summary>
        public List<CandidatePlaneDebugInfo> CandidatePlaneElevations = new List<CandidatePlaneDebugInfo>();

        /// <summary>Per-detection matching diagnostics for this pass (empty if none).</summary>
        public List<DetectionMatchDiagnostics> DetectionDiagnostics = new List<DetectionMatchDiagnostics>();

        /// <summary>
        /// The Stage 1 crop rectangle used this pass, in the ROTATED FULL
        /// CAMERA FRAME's pixel coordinates (not the smaller pre-crop
        /// sub-region), so SampledRegionOverlay can scale it against the
        /// screen. Reflects the narrow-crop retry's region if one ran.
        /// </summary>
        public RectInt Stage1SampledRegionInFullFramePixels;

        /// <summary>The rotated full camera frame's dimensions this pass, needed to scale Stage1SampledRegionInFullFramePixels against the screen.</summary>
        public Vector2Int RotatedFullFrameDimensions;

        /// <summary>
        /// One entry per edge-verified Stage 1 peak this pass, populated on
        /// every pass (not just the matching-enabled one) so the debug
        /// overlay updates live. Heading is the current pass's raw Stage 2
        /// reading during confirmation samples; switches to the final
        /// accumulated heading once a match is built.
        /// </summary>
        public List<DetectionOverlayInfo> DetectionOverlayInfos = new List<DetectionOverlayInfo>();
    }

    /// <summary>One detected peak's screen position paired with its heading, for the overlay. Kept paired so they can't drift out of sync.</summary>
    public readonly struct DetectionOverlayInfo
    {
        /// <summary>Pixel position in the rotated full camera frame, same space as Stage1SampledRegionInFullFramePixels.</summary>
        public readonly Vector2Int PixelPosition;

        /// <summary>Stage 2's raw (dx,dy) heading, image-space (+y down), same convention as CvDetection.Stage2DxDy.</summary>
        public readonly Vector2 Heading;

        public DetectionOverlayInfo(Vector2Int pixelPosition, Vector2 heading)
        {
            PixelPosition = pixelPosition;
            Heading = heading;
        }
    }

    /// <summary>How a gaze-based match was resolved, for debug display. A plain enum since gaze-based matching only ever tracks the latest attempt.</summary>
    public enum GazeMatchMethod
    {
        /// <summary>No match this attempt.</summary>
        None,

        /// <summary>Exactly one altitude candidate -- no heading tie-break needed.</summary>
        AltitudeAlone,

        /// <summary>Multiple altitude candidates -- resolved via apparent-heading tie-break.</summary>
        AltitudeAndHeading
    }

    /// <summary>Snapshot of the most recent gaze-alignment sample, for AlignmentDebugDisplay. Updated once per gazeSampleIntervalSeconds, overwritten each sample.</summary>
    public class GazeDebugState
    {
        /// <summary>False if gaze evaluation didn't run this sample (not GazeBased state, or no Camera.main yet). When false, other fields are stale.</summary>
        public bool GazeActiveThisSample;

        /// <summary>Camera pitch (degrees) at the time of this sample.</summary>
        public float CameraPitchDegrees;

        /// <summary>Instantaneous (sample-to-sample) angular velocity, degrees/second.</summary>
        public float AngularVelocityDegreesPerSecond;

        /// <summary>The configured threshold being compared against, captured for accurate display.</summary>
        public float AngularVelocityThresholdDegreesPerSecond;

        /// <summary>True if velocity was at/under the threshold this sample.</summary>
        public bool WithinVelocityThreshold;

        /// <summary>
        /// True if this sample exceeded the velocity threshold but was
        /// forgiven as jitter (within gazeJitterBufferRadiusDegrees of the
        /// last genuinely-slow sample) -- hold streak stayed alive. Distinct
        /// from WithinVelocityThreshold (the true comparison) -- fixes a bug
        /// where forgiven-jitter samples were reported as "SLOW ENOUGH".
        /// </summary>
        public bool JitterForgiven;

        /// <summary>Current length of the continuous "held steady" streak, in seconds.</summary>
        public float HoldStreakSeconds;

        /// <summary>The configured hold-duration requirement, captured for accurate display.</summary>
        public float RequiredHoldSeconds;

        /// <summary>True once HoldStreakSeconds reached RequiredHoldSeconds and a match attempt ran this sample.</summary>
        public bool HoldThresholdReached;

        /// <summary>How many candidates passed the altitude criterion this attempt (meaningful only if HoldThresholdReached).</summary>
        public int AltitudeCandidateCount;

        /// <summary>How the most recent match attempt was resolved (or None).</summary>
        public GazeMatchMethod LastMatchMethod;

        /// <summary>The matched plane's icao24, if LastMatchMethod isn't None.</summary>
        public string MatchedPlaneIcao24;

        /// <summary>The matched plane's callsign, if available.</summary>
        public string MatchedPlaneCallsign;

        /// <summary>The yaw correction (degrees) applied by the most recent successful match.</summary>
        public float LastYawCorrectionDegrees;

        // fields below are populated by the regime methods only when they commit to a match; check LastMatchMethod != None first

        /// <summary>Which altitude regime produced the most recent match attempt.</summary>
        public string LastMatchRegime;

        /// <summary>Camera elevation at the moment of the most recent match.</summary>
        public float LastMatchCameraElevationDegrees;

        /// <summary>Matched plane's elevation at the moment of the most recent match.</summary>
        public float LastMatchPlaneElevationDegrees;

        /// <summary>Absolute altitude error (degrees) for the most recent match.</summary>
        public float LastMatchAltitudeErrorDegrees;

        /// <summary>True if the heading/path-shape criterion was needed to resolve the most recent match.</summary>
        public bool LastMatchHeadingCriterionUsed;

        /// <summary>Heading/path-shape cosine similarity for the most recent match, if HeadingCriterionUsed.</summary>
        public float LastMatchHeadingSimilarity;

        /// <summary>For near-horizon matches: minimum pairwise altitude separation found among gating candidates.</summary>
        public float? LastMatchNearHorizonMinSeparationDegrees;
    }

    /// <summary>Snapshot of the confirmation tracker's state, for AlignmentDebugDisplay. Updated once per RunLoop iteration, latest-only.</summary>
    public class ConfirmationDebugState
    {
        /// <summary>True if a confirmation window is currently active.</summary>
        public bool WindowActive;

        /// <summary>Number of samples currently in the tracker's sliding window.</summary>
        public int SampleCount;

        /// <summary>Configured maximum window size (samples).</summary>
        public int MaxSamples;

        /// <summary>The most common peak count among samples in the window (0 if empty).</summary>
        public int CurrentMode;

        /// <summary>Fraction of samples in the window that equal CurrentMode exactly.</summary>
        public float AgreementRatio;

        /// <summary>The configured required agreement ratio, captured for accurate display.</summary>
        public float RequiredAgreementRatio;

        /// <summary>The most recently recorded sample's peak count.</summary>
        public int LatestSampleCount;

        /// <summary>True if the current window satisfies the confirmation condition as of this snapshot.</summary>
        public bool IsConfirmed;

        /// <summary>True if a confirmed detection was just acted on this iteration -- distinct from IsConfirmed, which could still be true after a later reset.</summary>
        public bool JustConfirmedThisIteration;
    }

    /// <summary>
    /// A persistent, human-readable record of WHY a gaze-based match was
    /// selected -- unlike GazeDebugState (overwritten every sample), only
    /// overwritten on a new match, so it stays readable until the next one.
    /// </summary>
    public class GazeMatchReport
    {
        /// <summary>When this match occurred (for display -- "how long ago").</summary>
        public DateTimeOffset Timestamp;

        /// <summary>Which altitude regime's logic produced this match.</summary>
        public string Regime; // "Near-Horizon" / "Mid-Altitude" / "Overhead"

        /// <summary>How the match was ultimately resolved.</summary>
        public GazeMatchMethod Method;

        public string MatchedPlaneIcao24;
        public string MatchedPlaneCallsign;

        /// <summary>The camera's elevation angle at the moment of matching.</summary>
        public float CameraElevationDegrees;

        /// <summary>The matched plane's elevation angle at the moment of matching.</summary>
        public float PlaneElevationDegrees;

        /// <summary>Absolute altitude error (degrees) between camera and matched plane -- always populated, all regimes filter on altitude first.</summary>
        public float AltitudeErrorDegrees;

        /// <summary>How many candidates passed the altitude criterion before any tie-break.</summary>
        public int AltitudeCandidateCount;

        /// <summary>True if a heading/path-shape tie-break was needed (multiple altitude candidates). False means the heading fields below aren't populated.</summary>
        public bool HeadingCriterionUsed;

        /// <summary>Heading/path-shape similarity for the matched plane (cosine, [-1,1], 1=perfect match). Only populated if HeadingCriterionUsed.</summary>
        public float HeadingSimilarity;

        /// <summary>The angular error implied by HeadingSimilarity (acos in degrees, 0=perfect, 180=opposite). Only populated if HeadingCriterionUsed.</summary>
        public float HeadingErrorDegrees;

        /// <summary>For near-horizon matches only: minimum pairwise altitude separation among gating candidates. Null for other regimes.</summary>
        public float? NearHorizonMinSeparationDegrees;

        /// <summary>The yaw correction (degrees) this match applied.</summary>
        public float YawCorrectionDegrees;
    }
}