using System.Text;
using UnityEngine;
using UnityEngine.UI;

namespace PlaneTracker
{
    /// <summary>
    /// Displays AlignmentPipeline's debug state via OnGUI: detection
    /// status, elevation angles, matching criterion, gaze-based tracking
    /// state, and the camera offset transform readout. CV sections reflect
    /// the latest pass; gaze sections reflect the latest gaze sample
    /// (independent cadence). Shows only the latest results -- no history.
    /// </summary>
    public class AlignmentDebugDisplay : MonoBehaviour
    {
        [Header("Display")]
        [SerializeField] private int fontSize = 14;
        [SerializeField] private Color textColor = Color.white;
        [SerializeField] private Vector2 screenOffset = new Vector2(10, 10);

        [Header("Debug Reset Button")]
        [Tooltip("Screen position (from top-left) for the alignment reset button.")]
        [SerializeField] private Vector2 resetButtonScreenOffset = new Vector2(10, 1450);
        [SerializeField] private Vector2 resetButtonSize = new Vector2(320, 50);

        [Header("Toggle Debug Output")]
        [SerializeField] private Button toggleDebugOutputButton;
        [SerializeField] private bool showDebugOutput = false;

        [Header("Toggle Alignment State ")]
        [SerializeField] private Button toggleAlginmentStateButton;
        private GUIStyle _style;
        private readonly StringBuilder _sb = new StringBuilder();

        private void OnGUI()
        {
            if (_style == null)
            {
                _style = new GUIStyle(GUI.skin.label)
                {
                    fontSize = fontSize,
                    normal = { textColor = textColor }
                };
            }

            _sb.Clear();
            AppendPassState();
            _sb.AppendLine();
            AppendConfirmationState();
            _sb.AppendLine();
            AppendGazeState();
            _sb.AppendLine();
            AppendGazeMatchReport();
            _sb.AppendLine();
            AppendCameraOffsetState();

            if (showDebugOutput)
            {
                GUI.Label(new Rect(screenOffset.x, screenOffset.y, 600, 1700), _sb.ToString(), _style);
            }

            //DrawResetButton();
        }

        private void OnEnable()
        {
            toggleDebugOutputButton.onClick.AddListener(ButtonPressed);
            toggleAlginmentStateButton.onClick.AddListener(AlignmentButtonPressed);
        }

        private void OnDisable()
        {
            toggleDebugOutputButton.onClick.RemoveListener(ButtonPressed);
            toggleAlginmentStateButton.onClick.RemoveListener(AlignmentButtonPressed);
        }

        private void Update()
        {
            if (AlignmentPipeline.Instance != null && AlignmentPipeline.Instance.GetSignedCameraPitchDegrees() < 0f)
            {
                //toggleAlginmentStateButton.GetComponentInChildren<Text>().text = "Reset Alignmnet Tracking";
                toggleAlginmentStateButton.interactable = true;
            }
            else
            {
                //toggleAlginmentStateButton.GetComponentInChildren<Text>().text = "DISABLED Reset Alignment Tracking";
                toggleAlginmentStateButton.interactable = false;
            }
        }

        private void ButtonPressed()
        {
            showDebugOutput = !showDebugOutput;
        }

        private void AlignmentButtonPressed()
        {
            AlignmentPipeline.Instance.ResetAlignmentTracking();
        }

        /// <summary>
        /// DEBUG-ONLY reset button, visible only when the camera is below
        /// the horizon (avoids accidental taps mid-tracking). Calls
        /// ResetAlignmentTracking(), which re-arms gaze and CV without
        /// touching the applied yaw correction.
        /// Reads pitch LIVE (not from LastPassDebugState, which goes stale
        /// while alignment is Paused/locked -- exactly when this is needed).
        /// </summary>
        private void DrawResetButton()
        {
            if (AlignmentPipeline.Instance == null)
                return;

            float pitchDegrees = AlignmentPipeline.Instance.GetSignedCameraPitchDegrees();
            bool belowHorizon = pitchDegrees < 0f;

            GUI.enabled = belowHorizon;

            var buttonRect = new Rect(
                resetButtonScreenOffset.x, resetButtonScreenOffset.y,
                resetButtonSize.x, resetButtonSize.y);

            string label = belowHorizon
                ? "Reset Alignment Tracking"
                : "Reset Alignment Tracking (point below horizon)";

            if (GUI.Button(buttonRect, label))
            {
                AlignmentPipeline.Instance.ResetAlignmentTracking();
            }

            GUI.enabled = true;
        }

        private void AppendPassState()
        {
            _sb.AppendLine("=== Alignment Pipeline ===");

            if (AlignmentPipeline.Instance == null)
            {
                _sb.AppendLine("AlignmentPipeline not present in scene.");
                return;
            }

            AlignmentDebugState state = AlignmentPipeline.Instance.LastPassDebugState;
            if (state == null)
            {
                _sb.AppendLine("No pass has run yet.");
                return;
            }

            _sb.AppendLine($"Camera pitch: {state.CameraPitchDegrees:F1} deg");
            _sb.AppendLine($"Camera heading: {FormatCameraHeading()}");

            if (!state.PipelineRanThisPass)
            {
                _sb.AppendLine("Pipeline SKIPPED this pass (below horizon).");
                return;
            }

            _sb.AppendLine($"Detection occurred: {(state.AnyDetectionOccurred ? "YES" : "no")}");

            _sb.AppendLine();
            _sb.AppendLine($"-- Candidate planes ({state.CandidatePlaneElevations.Count}) --");
            if (state.CandidatePlaneElevations.Count == 0)
            {
                _sb.AppendLine("  (none currently relevant)");
            }
            else
            {
                foreach (CandidatePlaneDebugInfo candidate in state.CandidatePlaneElevations)
                {
                    string callsign = string.IsNullOrWhiteSpace(candidate.Callsign) ? candidate.Icao24 : candidate.Callsign.Trim();
                    _sb.AppendLine($"  {callsign}: elevation {candidate.ElevationDegrees:F1} deg");
                }
            }

            _sb.AppendLine();
            _sb.AppendLine($"-- Detections ({state.DetectionDiagnostics.Count}) --");
            if (state.DetectionDiagnostics.Count == 0)
            {
                _sb.AppendLine("  (none)");
            }
            else
            {
                for (int i = 0; i < state.DetectionDiagnostics.Count; i++)
                {
                    AppendDetectionDiagnostics(i, state.DetectionDiagnostics[i]);
                }
            }
        }

        private void AppendDetectionDiagnostics(int index, DetectionMatchDiagnostics diag)
        {
            _sb.AppendLine($"  Detection {index}: elevation {diag.DetectionElevationDegrees:F1} deg, " +
                            $"confidence {diag.Detection.Confidence:F2}, regime: {diag.Regime}");

            _sb.AppendLine($"    {FormatCandidateCountLabel(diag)}: {diag.CandidateCount} candidate(s)");

            if (diag.MatchedPlane != null)
            {
                string callsign = string.IsNullOrWhiteSpace(diag.MatchedPlane.OpenSky?.Callsign)
                    ? diag.MatchedPlane.Icao24
                    : diag.MatchedPlane.OpenSky.Callsign.Trim();
                _sb.AppendLine($"    MATCHED ({FormatCvMatchMethod(diag.Method)}): {callsign}, " +
                                $"yaw correction {diag.YawCorrectionDegrees:F2} deg");
            }
            else
            {
                _sb.AppendLine("    No match.");
            }
        }

        /// <summary>The candidate-count label is regime-dependent (usable heading / heading-gate survivors / altitude-tolerance survivors), so wording matches what was actually counted.</summary>
        private static string FormatCandidateCountLabel(DetectionMatchDiagnostics diag)
        {
            switch (diag.Regime)
            {
                case "Overhead":
                    return "Heading criterion (usable candidates)";
                case "Mid-Altitude":
                    return "Heading gate (survivors)";
                case "Near-Horizon":
                    return "Altitude criterion (within tolerance)";
                default:
                    return "Candidates";
            }
        }

        private static string FormatCvMatchMethod(CvMatchMethod method)
        {
            switch (method)
            {
                case CvMatchMethod.HeadingOnly:
                    return "heading only";
                case CvMatchMethod.HeadingFilteredThenAltitude:
                    return "heading-filtered, altitude tie-break";
                case CvMatchMethod.AltitudeAlone:
                    return "altitude alone";
                case CvMatchMethod.AltitudeThenHeading:
                    return "altitude + heading tie-break";
                default:
                    return "none";
            }
        }

        /// <summary>
        /// Reads Camera.main's LIVE world-space Y rotation each call, not
        /// AlignmentDebugState (which updates only once per pass). Since
        /// cameraOffsetTransform is the camera's parent, world-space
        /// heading already reflects the alignment correction.
        /// </summary>
        private static string FormatCameraHeading()
        {
            if (Camera.main == null)
                return "N/A (no camera)";

            float headingDegrees = Camera.main.transform.eulerAngles.y;
            int roundedDegrees = Mathf.RoundToInt(headingDegrees) % 360;
            if (roundedDegrees < 0)
                roundedDegrees += 360; // guard against a rounding edge case landing just below 0

            return $"{roundedDegrees}deg {SkyMath.CompassDirectionName(headingDegrees)}";
        }

        /// <summary>Displays the confirmation tracker's live state: window activity, sample count, mode/agreement vs. threshold, and recent evaluation outcome.</summary>
        private void AppendConfirmationState()
        {
            _sb.AppendLine("=== CV Detection Confirmation ===");

            if (AlignmentPipeline.Instance == null)
            {
                _sb.AppendLine("AlignmentPipeline not present in scene.");
                return;
            }

            ConfirmationDebugState confirmation = AlignmentPipeline.Instance.LastConfirmationState;
            if (confirmation == null)
            {
                _sb.AppendLine("No confirmation check has run yet.");
                return;
            }

            if (!confirmation.WindowActive)
            {
                _sb.AppendLine("No confirmation window active (no recent detection).");
                return;
            }

            _sb.AppendLine($"Window: {confirmation.SampleCount}/{confirmation.MaxSamples} samples, " +
                            $"latest sample: {confirmation.LatestSampleCount} peak(s)");

            // "how close to the boundary" framing, same as gaze's velocity readout
            string agreementVerdict = confirmation.AgreementRatio >= confirmation.RequiredAgreementRatio
                ? "MEETS threshold"
                : "below threshold";
            _sb.AppendLine($"Mode: {confirmation.CurrentMode} peak(s), agreement {confirmation.AgreementRatio * 100f:F0}% " +
                            $"(required {confirmation.RequiredAgreementRatio * 100f:F0}%) -- {agreementVerdict}");

            if (confirmation.JustConfirmedThisIteration)
            {
                _sb.AppendLine("CONFIRMED this iteration -- matching pass just ran.");
            }
            else
            {
                _sb.AppendLine(confirmation.IsConfirmed
                    ? "Confirmed (awaiting next iteration's match pass)."
                    : "Not yet confirmed.");
            }
        }

        /// <summary>Displays gaze-based alignment's live tracking state: hold-steady velocity check, hold-streak progress, and match resolution once attempted.</summary>
        private void AppendGazeState()
        {
            _sb.AppendLine("=== Gaze-Based Alignment ===");

            if (AlignmentPipeline.Instance == null)
            {
                _sb.AppendLine("AlignmentPipeline not present in scene.");
                return;
            }

            _sb.AppendLine($"Alignment state: {AlignmentPipeline.Instance.CurrentAlignmentState}");

            GazeDebugState gaze = AlignmentPipeline.Instance.LastGazeState;
            if (gaze == null)
            {
                _sb.AppendLine("No gaze sample has run yet.");
                return;
            }

            if (!gaze.GazeActiveThisSample)
            {
                // covers CvBased/Paused/no-camera -- state above already distinguishes those
                _sb.AppendLine("Gaze evaluation INACTIVE this sample.");
                return;
            }

            _sb.AppendLine($"Gaze camera pitch: {gaze.CameraPitchDegrees:F1} deg");

            // three-way verdict since a fast sample can still be forgiven as jitter (fixes a bug
            // where forgiven samples were misreported as "SLOW ENOUGH")
            string velocityVerdict = gaze.WithinVelocityThreshold
                ? "SLOW ENOUGH"
                : (gaze.JitterForgiven ? "too fast (JITTER FORGIVEN)" : "too fast");
            float velocityRatio = gaze.AngularVelocityThresholdDegreesPerSecond > 0f
                ? gaze.AngularVelocityDegreesPerSecond / gaze.AngularVelocityThresholdDegreesPerSecond
                : 0f;
            _sb.AppendLine($"Angular velocity: {gaze.AngularVelocityDegreesPerSecond:F2} deg/s " +
                            $"(threshold {gaze.AngularVelocityThresholdDegreesPerSecond:F2} deg/s, " +
                            $"{velocityRatio * 100f:F0}% of threshold) -- {velocityVerdict}");

            // hold-streak progress toward triggering a match attempt
            float holdRatio = gaze.RequiredHoldSeconds > 0f
                ? Mathf.Clamp01(gaze.HoldStreakSeconds / gaze.RequiredHoldSeconds)
                : 0f;
            _sb.AppendLine($"Hold streak: {gaze.HoldStreakSeconds:F1}s / {gaze.RequiredHoldSeconds:F1}s " +
                            $"({holdRatio * 100f:F0}%){(gaze.HoldThresholdReached ? " -- MATCHING ACTIVE" : "")}");

            if (!gaze.HoldThresholdReached)
                return; // nothing further until match attempts begin

            _sb.AppendLine($"Altitude criterion: {gaze.AltitudeCandidateCount} candidate(s) within tolerance");

            switch (gaze.LastMatchMethod)
            {
                case GazeMatchMethod.None:
                    _sb.AppendLine("No match.");
                    break;

                case GazeMatchMethod.AltitudeAlone:
                case GazeMatchMethod.AltitudeAndHeading:
                    string methodLabel = gaze.LastMatchMethod == GazeMatchMethod.AltitudeAlone
                        ? "altitude alone"
                        : "altitude + heading tie-break";
                    string callsign = string.IsNullOrWhiteSpace(gaze.MatchedPlaneCallsign)
                        ? gaze.MatchedPlaneIcao24
                        : gaze.MatchedPlaneCallsign.Trim();
                    _sb.AppendLine($"MATCHED ({methodLabel}): {callsign}, yaw correction {gaze.LastYawCorrectionDegrees:F2} deg");
                    break;
            }
        }

        /// <summary>Displays the persistent report of why the most recent gaze-based match was selected -- only overwritten on a new match, unlike AppendGazeState.</summary>
        private void AppendGazeMatchReport()
        {
            _sb.AppendLine("=== Last Gaze Match Report (persistent) ===");

            if (AlignmentPipeline.Instance == null)
            {
                _sb.AppendLine("AlignmentPipeline not present in scene.");
                return;
            }

            GazeMatchReport report = AlignmentPipeline.Instance.LastGazeMatchReport;
            if (report == null)
            {
                _sb.AppendLine("No gaze-based match has occurred yet.");
                return;
            }

            System.TimeSpan age = System.DateTimeOffset.UtcNow - report.Timestamp;
            string callsign = string.IsNullOrWhiteSpace(report.MatchedPlaneCallsign)
                ? report.MatchedPlaneIcao24
                : report.MatchedPlaneCallsign.Trim();

            _sb.AppendLine($"{callsign} -- {age.TotalSeconds:F0}s ago");
            _sb.AppendLine($"Regime: {report.Regime}, method: {FormatMethod(report.Method)}, " +
                            $"{report.AltitudeCandidateCount} candidate(s) considered");

            _sb.AppendLine($"Altitude: camera {report.CameraElevationDegrees:F2} deg vs. plane " +
                            $"{report.PlaneElevationDegrees:F2} deg -- error {report.AltitudeErrorDegrees:F2} deg");

            if (report.HeadingCriterionUsed)
            {
                _sb.AppendLine($"Heading: similarity {report.HeadingSimilarity:F3} (1.0 = perfect match, " +
                                $"-1.0 = exactly opposite) -- error {report.HeadingErrorDegrees:F1} deg");
            }
            else
            {
                _sb.AppendLine("Heading: not needed (altitude alone was unambiguous)");
            }

            if (report.NearHorizonMinSeparationDegrees.HasValue)
            {
                _sb.AppendLine($"Near-horizon confidence: closest candidate pair was " +
                                $"{report.NearHorizonMinSeparationDegrees.Value:F2} deg apart");
            }

            _sb.AppendLine($"Yaw correction applied: {report.YawCorrectionDegrees:F2} deg");
        }

        private static string FormatMethod(GazeMatchMethod method)
        {
            switch (method)
            {
                case GazeMatchMethod.AltitudeAlone:
                    return "altitude alone";
                case GazeMatchMethod.AltitudeAndHeading:
                    return "altitude + heading/path-shape tie-break";
                default:
                    return "none";
            }
        }

        private void AppendCameraOffsetState()
        {
            _sb.AppendLine("=== Camera Offset Transform ===");

            Transform offset = AlignmentPipeline.Instance != null ? AlignmentPipeline.Instance.CameraOffsetTransform : null;

            if (offset == null)
            {
                _sb.AppendLine("(not assigned)");
                return;
            }

            Vector3 pos = offset.position;
            Vector3 euler = offset.eulerAngles;

            _sb.AppendLine($"Position: ({pos.x:F2}, {pos.y:F2}, {pos.z:F2})");
            _sb.AppendLine($"Rotation (euler): X={euler.x:F2}  Y={euler.y:F2}  Z={euler.z:F2}");
        }
    }
}