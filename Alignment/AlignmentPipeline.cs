using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Collections;
using Unity.InferenceEngine;
using UnityEngine;
using UnityEngine.XR.ARFoundation;

namespace PlaneTracker
{
    /// <summary>
    /// Drives the two-stage CV detection pipeline for AR true-north
    /// alignment. Each pass:
    ///   1. Reads camera pitch (signed -90..90). Below 0 (below horizon) -> skipped entirely.
    ///   2. Above 60 deg -> Stage 1 input is a 256x256 crop downsampled to
    ///      128x128. At/below 60 deg -> a native 128x128 crop, not downsampled.
    ///   3. If the 256->128 attempt finds zero detections, an immediate
    ///      second attempt uses the 128x128 native crop, same pass.
    ///   4. Heatmap threshold fixed at 0.8. Peaks near the crop's edge (outer edgeMarginRatio,
    ///      default 20%) are individually re-verified
    ///      (FilterEdgePeaksByReVerification) since false positives are more
    ///      common there.
    ///   5. Stage 2 runs on a crop the SAME SIZE as whichever Stage 1 crop
    ///      found that peak, keeping resolution/FOV consistent. Only runs on a CONFIRMED detection.
    ///   6. Each peak pixel converts to a world-space direction via
    ///      CameraRayCalculator (device-accurate intrinsics).
    ///   7. Detections match against relevant OpenSky planes via AlignmentMatcher.
    ///   8. Each match's yaw correction applies via smoothing (default
    ///      0.25s) to cameraOffsetTransform's Y rotation only.
    ///
    /// SUSTAINED-DETECTION CONFIRMATION: normal polling is stage1IntervalWhenNoneFoundSeconds
    /// (default 0.5s), no matching attempted. Any detection starts/
    /// refreshes a confirmationWindowSeconds (default 1s) window, speeding
    /// polling to confirmationPollIntervalSeconds (0.1s), feeding each
    /// sample's peak count into a DetectionConfirmationTracker (sliding-
    /// window mode+tolerance check). Matching only runs once the tracker
    /// reports IsConfirmed, via one final Stage 1 re-run - never on an
    /// individual unconfirmed sample. If the window expires unconfirmed,
    /// that's a valid "no real plane" outcome and the tracker resets.
    ///
    /// GAZE-BASED FALLBACK: before any CV match
    /// has ever succeeded (state == BothActive), camera forward is
    /// continuously sampled. If above horizon and instantaneous angular
    /// velocity stays under a DYNAMIC threshold (from nearby candidates'
    /// own apparent angular speed - see ComputeDynamicVelocityThreshold,
    /// not a fixed constant) for gazeRequiredHoldSeconds, a gaze-based
    /// match is attempted via one of three altitude-regime strategies (see
    /// TryGazeBasedMatch): near-horizon (candidate-count + pairwise
    /// altitude separation gated), mid-altitude (altitude-first, heading
    /// tie-break), or near-overhead (3-point path-heading comparison, since
    /// altitude alone is unreliable near zenith). A successful match
    /// applies a smoothed yaw correction and transitions state to
    /// GazeLockedCvActive, permanently stopping gaze re-evaluation -
    /// unlike a CV match, it does not fully lock alignment: CV keeps
    /// running and can still find its own match. See GazeAlignmentRoutine.

    ///
    /// ALIGNMENT STATE MACHINE: CurrentAlignmentState is GazeBased, CvBased,
    /// or Paused. Starts GazeBased. First successful CV match transitions
    /// to CvBased permanently, until OnApplicationPause(true) resets to
    /// GazeBased (a CV match's confidence isn't assumed to hold after an
    /// arbitrary background period) -- UNLESS explicitly paused via
    /// SetAlignmentPaused(true), which takes priority over OS pause/resume.
    /// While Paused, both the CV loop and gaze-hold evaluation stop entirely.
    /// </summary>
    public class AlignmentPipeline : MonoBehaviour
    {
        public static AlignmentPipeline Instance { get; private set; }

        /// <summary>Read-only access to the camera offset transform being corrected, for debug display.</summary>
        public Transform CameraOffsetTransform => cameraOffsetTransform;

        /// <summary>Snapshot of the most recently completed pass. Overwritten each pass.</summary>
        public AlignmentDebugState LastPassDebugState { get; private set; } = new AlignmentDebugState();

        /// <summary>Live snapshot of gaze-based alignment's tracking/matching state. Updated every gaze sample.</summary>
        public GazeDebugState LastGazeState { get; private set; } = new GazeDebugState();

        /// <summary>Persistent record of the most recent gaze-based match decision -- unlike LastGazeState (overwritten every sample), only overwritten on a new match. Null until the first one.</summary>
        public GazeMatchReport LastGazeMatchReport { get; private set; }

        /// <summary>Snapshot of the confirmation tracker's state. Overwritten each RunLoop iteration.</summary>
        public ConfirmationDebugState LastConfirmationState { get; private set; } = new ConfirmationDebugState();

        /// <summary>Fired every time Stage 1 is actually invoked -- for a "pipeline is running" indicator. Up to twice per pass if the narrow-crop retry runs.</summary>
        public event Action OnStage1Invoked;

        [Header("AR Foundation")]
        [SerializeField] private ARCameraManager cameraManager;

        [Header("Camera Offset (Alignment Target)")]
        [Tooltip("The transform whose horizontal (Y) rotation is corrected to align with true north. Must be a PARENT of the AR camera, not the camera itself.")]
        [SerializeField] private Transform cameraOffsetTransform;

        [Header("Models")]
        [SerializeField] private ModelAsset stage1ModelAsset;
        [SerializeField] private ModelAsset stage2ModelAsset;
        [SerializeField] private BackendType backendType = BackendType.GPUCompute;

        [Header("Pipeline Settings")]
        [Tooltip("Resolution fed into both models (fixed by model architecture).")]
        [SerializeField] private int modelInputSize = 128;
        [Tooltip("Fixed heatmap confidence threshold -- higher than TwoStagePipeline's tunable debug default, since a false positive here corrupts the correction rather than just a visualization.")]
        [SerializeField] private float heatmapThreshold = 0.8f;
        [Tooltip("Minimum pixel separation (32x32 heatmap space) between distinct peaks.")]
        [SerializeField] private int minPeakSeparation = 2;

        [Header("Edge-Peak Re-Verification")]
        [Tooltip("Peaks within this fraction of the crop's edge (model-input pixel space) are re-verified by re-running Stage 1 centered on them -- false positives are more common near crop edges.")]
        [Range(0f, 0.5f)]
        [SerializeField] private float edgeMarginRatio = 0.2f;

        [Header("Runtime Crop Size Decision")]
        [Tooltip("Camera pitch (degrees) above which the wide 256->128 downsampled crop is used instead of the native 128x128 crop.")]
        [SerializeField] private float highAltitudeThresholdDegrees = 60f;
        [Tooltip("Camera pitch (degrees) below which the pipeline is skipped entirely (below horizon).")]
        [SerializeField] private float minimumAltitudeThresholdDegrees = 0f;
        [Tooltip("Stage 1 crop size above highAltitudeThresholdDegrees, downsampled to modelInputSize.")]
        [SerializeField] private int wideCropSize = 256;
        [Tooltip("Stage 1 crop size at/below highAltitudeThresholdDegrees -- equal to modelInputSize, not downsampled.")]
        [SerializeField] private int narrowCropSize = 128;

        [Header("Polling Cadence")]
        [Tooltip("Seconds between Stage 1 attempts with no confirmation window active (normal, slow polling).")]
        [SerializeField] private float stage1IntervalWhenNoneFoundSeconds = 0.5f;

        [Header("Sustained-Detection Confirmation")]
        [Tooltip("Seconds a confirmation window stays active since the MOST RECENT detection -- refreshed on every new detection, not just the first.")]
        [SerializeField] private float confirmationWindowSeconds = 1f;
        [Tooltip("Seconds between Stage 1 attempts while a confirmation window is active (fast polling).")]
        [SerializeField] private float confirmationPollIntervalSeconds = 0.1f;
        [Tooltip("Maximum samples retained in the sliding confirmation window (roughly confirmationWindowSeconds / confirmationPollIntervalSeconds).")]
        [SerializeField] private int confirmationMaxSamples = 10;
        [Tooltip("Minimum fraction of samples in the window equal to the mode for a detection to count as CONFIRMED. Tune lower if confirmation feels too strict/slow, higher if false positives get through.")]
        [Range(0f, 1f)]
        [SerializeField] private float confirmationRequiredModeAgreementRatio = 0.7f;

        [Header("Stage 2 Heading Accumulation")]
        [Tooltip("Stage 2 runs on every confirmation-window sample with edge-verified peaks, accumulating (dx,dy) readings. Once confirmed, readings whose angular distance from the circular-mean reference exceeds this threshold are discarded as outliers before averaging the rest.")]
        [SerializeField] private float headingOutlierThresholdDegrees = 70f;

        [Header("Orientation")]
        [Tooltip("Rotation correction applied before cropping -- MUST match TwoStagePipeline's confirmed-correct value, since CameraRayCalculator's intrinsics remap depends on it.")]
        [SerializeField]
        private CameraImageCropper.RotationCorrection rotationCorrection =
            CameraImageCropper.RotationCorrection.Rotate90Clockwise;

        /// <summary>Public accessor for rotationCorrection -- needed by CameraPreviewSampler to replay the same rotation for its 30fps preview.</summary>
        public CameraImageCropper.RotationCorrection RotationCorrection => rotationCorrection;

        [Header("CV Altitude Regimes")]
        [Tooltip("Detection elevation above which pure heading-based matching (Regime 1: overhead) is used -- no altitude filtering, since altitude is unreliable near zenith.")]
        [SerializeField] private float cvOverheadThresholdDegrees = 60f;
        [Tooltip("Detection elevation below which altitude-first matching (Regime 3: near-horizon) is used. Between this and cvOverheadThresholdDegrees is Regime 2 (mid-altitude): candidates below a heading-error threshold, closest altitude wins.")]
        [SerializeField] private float cvNearHorizonThresholdDegrees = 30f;

        [Header("Regime 2: Mid-Altitude Matching")]
        [Tooltip("Candidates with heading error above this threshold are excluded from Regime 2's pool -- among survivors, lowest altitude error wins.")]
        [SerializeField] private float cvMidAltitudeHeadingThresholdDegrees = 20f;

        [Header("Regime 3: Near-Horizon (Altitude-First) Matching")]
        [Tooltip("Assumed combined GPS+OpenSky position uncertainty in meters for REGIME 3 -- tighter than gaze-based's near-horizon tolerance, since CV-detected altitude is far more precise.")]
        [SerializeField] private float cvNearHorizonAssumedPositionErrorMeters = 60f;
        [Tooltip("Floor on Regime 3's elevation tolerance regardless of distance.")]
        [SerializeField] private float cvNearHorizonMinToleranceDegrees = 0.2f;
        [Tooltip("Ceiling on Regime 3's elevation tolerance regardless of distance.")]
        [SerializeField] private float cvNearHorizonMaxToleranceDegrees = 2f;

        [Header("Altitude Matching Tolerance (Regime 2 tie-break)")]
        [Tooltip("Assumed combined GPS+OpenSky position uncertainty in meters, scaling elevation-angle tolerance with distance (closer = tighter, farther = looser, for the same absolute position error). Used by Regime 2's altitude tie-break.")]
        [SerializeField] private float assumedPositionErrorMeters = 150f;
        [Tooltip("Floor on elevation tolerance regardless of distance.")]
        [SerializeField] private float minToleranceDegrees = 0.5f;
        [Tooltip("Ceiling on elevation tolerance regardless of distance.")]
        [SerializeField] private float maxToleranceDegrees = 5f;

        private Worker _stage1Worker;
        private Worker _stage2Worker;
        private bool _isRunning;
        private Coroutine _loopRoutine;
        /// <summary>
        /// True for the exact duration of this pass's real
        /// TryAcquireLatestCpuImage call. CameraPreviewSampler checks this
        /// in ITS OWN LateUpdate (not Update) to skip acquiring its own
        /// preview frame the same Unity frame a real Stage 1 pass is already acquiring one.
        /// </summary>
        public bool IsAcquiringCpuImageThisFrame { get; private set; }

        private DetectionConfirmationTracker _detectionTracker;
        private HeadingAccumulator _headingAccumulator;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
        }

        private void Start()
        {
            var stage1Model = ModelLoader.Load(stage1ModelAsset);
            var stage2Model = ModelLoader.Load(stage2ModelAsset);

            _stage1Worker = new Worker(stage1Model, backendType);
            _stage2Worker = new Worker(stage2Model, backendType);

            _loopRoutine = StartCoroutine(RunLoop());
            _gazeRoutine = StartCoroutine(GazeAlignmentRoutine());
        }

        private IEnumerator RunLoop()
        {
            _isRunning = true;
            _detectionTracker = new DetectionConfirmationTracker(confirmationMaxSamples, confirmationRequiredModeAgreementRatio);
            _headingAccumulator = new HeadingAccumulator(headingOutlierThresholdDegrees);
            float confirmationWindowActiveUntil = -1f; // Time.time value; negative = not currently in a confirmation window

            while (_isRunning)
            {
                bool inConfirmationWindow = Time.time < confirmationWindowActiveUntil;

                float waitSeconds = inConfirmationWindow
                    ? confirmationPollIntervalSeconds
                    : stage1IntervalWhenNoneFoundSeconds;

                yield return new WaitForSeconds(waitSeconds);

                if (CurrentAlignmentState == AlignmentState.Paused)
                {
                    confirmationWindowActiveUntil = -1f;
                    _detectionTracker.Reset();
                    _headingAccumulator.Reset();
                    continue;
                }

                // sample-only pass -- matching gated on confirmation, so normal passes (including
                // every pass within a confirmation window) never run Stage 2/matching themselves
                int peakCount = 0;
                yield return StartCoroutine(RunSinglePass(allowMatching: false, onComplete: count => peakCount = count));

                if (peakCount > 0)
                {
                    // any detection (re)starts/refreshes the window from NOW, even if one was already in progress
                    confirmationWindowActiveUntil = Time.time + confirmationWindowSeconds;
                    _detectionTracker.RecordSample(peakCount);
                }
                else if (inConfirmationWindow)
                {
                    // zero-peak sample WITHIN an active window still counts (tolerance rule allows
                    // brief 0-peak samples) -- samples outside any window are excluded entirely
                    _detectionTracker.RecordSample(0);
                }

                // snapshot BEFORE any reset below, so the debug display reflects what was actually
                // evaluated this iteration, not an already-emptied tracker
                var confirmationState = new ConfirmationDebugState
                {
                    WindowActive = inConfirmationWindow || peakCount > 0,
                    SampleCount = _detectionTracker.Samples.Count,
                    MaxSamples = confirmationMaxSamples,
                    CurrentMode = _detectionTracker.GetMode(),
                    AgreementRatio = _detectionTracker.GetModeAgreementRatio(),
                    RequiredAgreementRatio = _detectionTracker.RequiredModeAgreementRatio,
                    LatestSampleCount = _detectionTracker.LatestSampleCount,
                    IsConfirmed = _detectionTracker.IsConfirmed
                };

                if (_detectionTracker.IsConfirmed)
                {
                    // confirmed -- re-run Stage 1 one more time for the freshest data, then match against it
                    yield return StartCoroutine(RunSinglePass(allowMatching: true, onComplete: _ => { }));

                    confirmationState.JustConfirmedThisIteration = true;

                    confirmationWindowActiveUntil = -1f;
                    _detectionTracker.Reset();
                    _headingAccumulator.Reset();
                }
                else if (inConfirmationWindow && Time.time >= confirmationWindowActiveUntil && _detectionTracker.Samples.Count > 0)
                {
                    // window expired without confirming -- a valid "no real plane" outcome. Reset
                    // so the next fresh detection starts a clean window.
                    _detectionTracker.Reset();
                    _headingAccumulator.Reset();
                }

                LastConfirmationState = confirmationState;
            }
        }

        private IEnumerator RunSinglePass(bool allowMatching, Action<int> onComplete)
        {
            var debugState = new AlignmentDebugState();

            float pitchDegrees = GetSignedCameraPitchDegrees();
            debugState.CameraPitchDegrees = pitchDegrees;

            if (pitchDegrees < minimumAltitudeThresholdDegrees)
            {
                // below horizon -- skip entirely this pass
                debugState.PipelineRanThisPass = false;
                LastPassDebugState = debugState;
                onComplete(0);
                yield break;
            }

            debugState.PipelineRanThisPass = true;
            debugState.CandidatePlaneElevations = BuildCandidatePlaneDebugInfo();

            bool useWideCrop = pitchDegrees > highAltitudeThresholdDegrees;
            int stage1CropSize = useWideCrop ? wideCropSize : narrowCropSize;

            // coordination flag for CameraPreviewSampler, which checks it in its own LateUpdate --
            // WaitForSeconds coroutines resume after Update() but before LateUpdate(), so LateUpdate
            // is the only place guaranteed to see this flag correctly set for the current frame
            IsAcquiringCpuImageThisFrame = true;
            bool acquired = CameraImageCropper.TryAcquireLatestCpuImage(cameraManager, out var cpuImage);
            IsAcquiringCpuImageThisFrame = false;
            if (!acquired)
            {
                LastPassDebugState = debugState;
                onComplete(0);
                yield break;
            }

            int lastVerifiedPeakCount = 0;

            using (cpuImage)
            {
                // pre-crop region sized to THIS pass's actual stage1CropSize (not a fixed
                // worst-case size). Stage 2's crop size matches this attempt's stage1CropSize
                // (256 wide / 128 narrow) rather than a fixed size independent of what Stage 1
                // used -- the margin derivation (see TwoStagePipeline notes) only requires
                // Stage 2's actual crop size as the margin, never assumed a fixed value.
                int sourceRegionSize = stage1CropSize + stage1CropSize;
                sourceRegionSize = Mathf.Min(sourceRegionSize, Mathf.Min(cpuImage.width, cpuImage.height));

                int sourceRegionX = (cpuImage.width - sourceRegionSize) / 2;
                int sourceRegionY = (cpuImage.height - sourceRegionSize) / 2;

                // publish this pass's crop geometry for CameraPreviewSampler's 30fps replay --
                // published unconditionally every real pass, even peak-less ones (still a valid crop worth previewing)
                CameraImageCropper.CurrentStage1CropConfig = new CameraImageCropper.Stage1CropConfig
                {
                    SourceRegionSize = sourceRegionSize,
                    Stage1CropSize = stage1CropSize,
                    ModelInputSize = modelInputSize,
                    IsValid = true
                };

                var regionConversionParams = new UnityEngine.XR.ARSubsystems.XRCpuImage.ConversionParams
                {
                    inputRect = new RectInt(sourceRegionX, sourceRegionY, sourceRegionSize, sourceRegionSize),
                    outputDimensions = new Vector2Int(sourceRegionSize, sourceRegionSize),
                    outputFormat = TextureFormat.RGB24,
                    transformation = UnityEngine.XR.ARSubsystems.XRCpuImage.Transformation.None
                };
                int regionSize = cpuImage.GetConvertedDataSize(regionConversionParams);
                var regionRgb = new NativeArray<byte>(regionSize, Allocator.Persistent);
                cpuImage.Convert(regionConversionParams, regionRgb);

                NativeArray<byte> rotatedRgb = CameraImageCropper.RotateRgb24(
                    regionRgb, sourceRegionSize, sourceRegionSize, rotationCorrection,
                    out int imgW, out int imgH);
                regionRgb.Dispose();

                CameraImageCropper.ComputeCenteredCropRect(
                    imgW, imgH, imgW / 2, imgH / 2, stage1CropSize,
                    out int stage1CropX, out int stage1CropY);

                // --- First Stage 1 attempt, using this pass's decided crop size ---
                List<DetectionMatchDiagnostics> diagnostics = RunStage1AndMatch(
                    rotatedRgb, imgW, imgH, stage1CropX, stage1CropY, stage1CropSize,
                    sourceRegionX, sourceRegionY, sourceRegionSize, allowMatching,
                    out bool firstAttemptFoundAnyPeaks, out int firstAttemptPeakCount,
                    out List<DetectionOverlayInfo> detectionPixelPositions);

                int usedCropX = stage1CropX;
                int usedCropY = stage1CropY;
                int usedCropSize = stage1CropSize;
                int verifiedPeakCount = firstAttemptPeakCount;

                // retry decision is based PURELY on whether Stage 1 found any peaks, decided
                // before any matching logic runs -- the retry is only about giving Stage 1 another
                // chance to detect something, not about improving match quality for existing detections
                if (useWideCrop && !firstAttemptFoundAnyPeaks)
                {
                    CameraImageCropper.ComputeCenteredCropRect(
                        imgW, imgH, imgW / 2, imgH / 2, narrowCropSize,
                        out int retryCropX, out int retryCropY);

                    // republish with the RETRY's actual crop size -- the earlier config still reflected the wide crop
                    CameraImageCropper.CurrentStage1CropConfig = new CameraImageCropper.Stage1CropConfig
                    {
                        SourceRegionSize = sourceRegionSize,
                        Stage1CropSize = narrowCropSize,
                        ModelInputSize = modelInputSize,
                        IsValid = true
                    };

                    diagnostics = RunStage1AndMatch(
                        rotatedRgb, imgW, imgH, retryCropX, retryCropY, narrowCropSize,
                        sourceRegionX, sourceRegionY, sourceRegionSize, allowMatching,
                        out _, out int retryPeakCount, out detectionPixelPositions);

                    usedCropX = retryCropX;
                    usedCropY = retryCropY;
                    usedCropSize = narrowCropSize;
                    verifiedPeakCount = retryPeakCount;
                }

                // "What we are currently inputting into our worker" -- reflects
                // the RETRY's region if a retry happened, since that's the one
                // actually last fed to Stage 1 this pass.
                //
                // IMPORTANT: these must be expressed relative to the ROTATED
                // FULL CAMERA FRAME (the whole visible feed), NOT relative to
                // our internal pre-crop sub-region -- SampledRegionOverlay
                // needs the full-frame reference to correctly scale against
                // the screen. Computed in two separately-verifiable steps to
                // avoid the kind of combined-derivation error that caused the
                // earlier CameraRayCalculator bug: (1) map the sampled
                // region's corners from rotated-pre-crop-region space back to
                // RAW full-sensor space (reusing the same inverse-rotation
                // logic as CameraRayCalculator, which is exercised/tested via
                // the ray calculations every pass), then (2) apply the
                // pipeline's own forward RotateRgb24 mapping to the RAW full
                // frame dimensions to get the rotated FULL FRAME position.
                RectInt sampledRegionInFullFrame = MapSampledRegionToRotatedFullFrame(
                    usedCropX, usedCropY, usedCropSize,
                    sourceRegionX, sourceRegionY, sourceRegionSize,
                    cpuImage.width, cpuImage.height);

                Vector2Int rotatedFullFrameDimensions = GetRotatedFullFrameDimensions(cpuImage.width, cpuImage.height);

                // TEMPORARY DIAGNOSTIC LOGGING -- remove once the 256-vs-512
                // discrepancy reported in project discussion is resolved.
                // Prints every value that feeds into the overlay's box size,
                // so the actual runtime numbers can be compared against what
                // static code review expects, rather than guessing further.
                //Debug.Log($"[AlignmentPipeline DIAG] pitch={pitchDegrees:F1} useWideCrop={useWideCrop} " +
                //          $"stage1CropSize(decided)={stage1CropSize} usedCropSize(actual)={usedCropSize} " +
                //          $"sourceRegionSize={sourceRegionSize} cpuImage=({cpuImage.width}x{cpuImage.height}) " +
                //          $"imgW/imgH(rotated pre-crop)=({imgW}x{imgH}) " +
                //          $"usedCrop=({usedCropX},{usedCropY},{usedCropSize}) " +
                //          $"sampledRegionInFullFrame={sampledRegionInFullFrame} " +
                //          $"rotatedFullFrameDimensions={rotatedFullFrameDimensions}");

                var detectionOverlayInfosInFullFrame = new List<DetectionOverlayInfo>();
                foreach (DetectionOverlayInfo info in detectionPixelPositions)
                {
                    Vector2 rawPixel = MapRotatedPreCropPixelToRawFullSensorPixel(
                        info.PixelPosition, sourceRegionX, sourceRegionY, sourceRegionSize);
                    Vector2Int rotatedFullFramePixel = MapRawFullSensorPixelToRotatedFullFrame(
                        rawPixel, cpuImage.width, cpuImage.height);

                    // heading is a DIRECTION, not a position -- doesn't go through the position
                    // transform above (that maps WHERE a point sits, not which way a vector points)
                    detectionOverlayInfosInFullFrame.Add(new DetectionOverlayInfo(rotatedFullFramePixel, info.Heading));
                }

                debugState.Stage1SampledRegionInFullFramePixels = sampledRegionInFullFrame;
                debugState.RotatedFullFrameDimensions = rotatedFullFrameDimensions;
                debugState.DetectionOverlayInfos = detectionOverlayInfosInFullFrame;

                debugState.DetectionDiagnostics = diagnostics;
                debugState.AnyDetectionOccurred = diagnostics.Count > 0;
                lastVerifiedPeakCount = verifiedPeakCount;

                List<AlignmentMatch> matches = ExtractSuccessfulMatches(diagnostics);
                ApplyMatches(matches);

                rotatedRgb.Dispose();
            }

            LastPassDebugState = debugState;
            onComplete(lastVerifiedPeakCount);
        }

        private List<CandidatePlaneDebugInfo> BuildCandidatePlaneDebugInfo()
        {
            var result = new List<CandidatePlaneDebugInfo>();

            foreach (Plane plane in GetRelevantCandidatePlanes())
            {
                if (plane.LocalState == null)
                    continue;

                float elevation = SkyMath.ElevationDegrees(plane.GetPredictedPosition());
                result.Add(new CandidatePlaneDebugInfo(plane.Icao24, plane.OpenSky?.Callsign, elevation));
            }

            return result;
        }

        private static List<AlignmentMatch> ExtractSuccessfulMatches(List<DetectionMatchDiagnostics> diagnostics)
        {
            var result = new List<AlignmentMatch>();
            foreach (DetectionMatchDiagnostics diag in diagnostics)
            {
                if (diag.MatchedPlane != null)
                {
                    result.Add(new AlignmentMatch(diag.Detection, diag.MatchedPlane, diag.YawCorrectionDegrees));
                }
            }
            return result;
        }

        /// <summary>
        /// Runs Stage 1 on the given crop; for every peak, runs Stage 2 and
        /// builds a CvDetection, then matches all detections against
        /// relevant OpenSky planes. Returns full per-detection diagnostics
        /// (empty if Stage 1 found no peaks -- distinct from entries that
        /// simply failed to match).
        /// </summary>
        private List<DetectionMatchDiagnostics> RunStage1AndMatch(
            NativeArray<byte> rotatedRgb, int imgW, int imgH,
            int stage1CropX, int stage1CropY, int stage1CropSize,
            int preCropRegionRawX, int preCropRegionRawY, int preCropRegionSize,
            bool allowMatching,
            out bool stage1FoundAnyPeaks,
            out int verifiedPeakCount,
            out List<DetectionOverlayInfo> detectionPixelPositions)
        {
            detectionPixelPositions = new List<DetectionOverlayInfo>();

            NativeArray<byte> stage1Rgb = CameraImageCropper.CropAndDownsampleRgb24(
                rotatedRgb, imgW, imgH, stage1CropX, stage1CropY, stage1CropSize, modelInputSize,
                out CameraImageCropper.CropInfo stage1CropInfo);

            Tensor<float> stage1Input = CameraImageCropper.ToNormalizedTensor(stage1Rgb, modelInputSize, modelInputSize);
            stage1Rgb.Dispose();

            _stage1Worker.Schedule(stage1Input);
            OnStage1Invoked?.Invoke();
            Tensor<float> heatmapGpu = _stage1Worker.PeekOutput() as Tensor<float>;
            Tensor<float> heatmap = heatmapGpu.ReadbackAndClone();
            stage1Input.Dispose();

            List<HeatmapPeakFinder.Peak> peaks = HeatmapPeakFinder.FindPeaks(heatmap, heatmapThreshold, minPeakSeparation);
            heatmap.Dispose();

            stage1FoundAnyPeaks = peaks.Count > 0;

            peaks = FilterEdgePeaksByReVerification(peaks, rotatedRgb, imgW, imgH, stage1CropSize, stage1CropInfo);

            // count fed to DetectionConfirmationTracker AFTER edge re-verification (a rejected
            // edge false-positive shouldn't count toward "sustained detection")
            verifiedPeakCount = peaks.Count;

            // Stage 2 now runs on EVERY pass with edge-verified peaks, including confirmation-
            // window samples, not just the final matching-enabled pass. Each reading is recorded
            // into _headingAccumulator regardless of allowMatching, so headings collected during
            // the window contribute to the final robust average. Detections (world rays) are only
            // built when allowMatching is true -- computing rays for every window sample would be wasted work.
            var detections = new List<CvDetection>();

            foreach (HeatmapPeakFinder.Peak peak in peaks)
            {
                Vector2 modelSpacePeak = new Vector2(peak.HeatmapX * 4f, peak.HeatmapY * 4f);
                Vector2Int origImageCoord = CameraImageCropper.MapModelCoordToOriginalImage(modelSpacePeak, stage1CropInfo);

                // Stage 2 crop size matches Stage 1's for this attempt (see sourceRegionSize comment above)
                CameraImageCropper.ComputeCenteredCropRect(
                    imgW, imgH, origImageCoord.x, origImageCoord.y, stage1CropSize,
                    out int stage2CropX, out int stage2CropY);

                NativeArray<byte> stage2Rgb = CameraImageCropper.CropAndDownsampleRgb24(
                    rotatedRgb, imgW, imgH, stage2CropX, stage2CropY, stage1CropSize, modelInputSize,
                    out _);

                Tensor<float> stage2Input = CameraImageCropper.ToNormalizedTensor(stage2Rgb, modelInputSize, modelInputSize);
                stage2Rgb.Dispose();

                _stage2Worker.Schedule(stage2Input);
                Tensor<float> vectorGpu = _stage2Worker.PeekOutput(0) as Tensor<float>;
                Tensor<float> confGpu = _stage2Worker.PeekOutput(1) as Tensor<float>;
                Tensor<float> vectorTensor = vectorGpu.ReadbackAndClone();
                Tensor<float> confTensor = confGpu.ReadbackAndClone();
                stage2Input.Dispose();

                float dx = vectorTensor[0, 0];
                float dy = vectorTensor[0, 1];
                float confidence = confTensor[0];
                vectorTensor.Dispose();
                confTensor.Dispose();

                // record into the accumulator EVERY time regardless of allowMatching -- confirmation-
                // window samples now contribute their headings too, not just the final pass
                _headingAccumulator.RecordReading(new Vector2(dx, dy), origImageCoord);

                // populate overlay info every pass too (not gated on allowMatching), so
                // SampledRegionOverlay updates live at up to the confirmation window's polling rate
                detectionPixelPositions.Add(new DetectionOverlayInfo(origImageCoord, new Vector2(dx, dy)));

                if (!allowMatching)
                {
                    // confirmation-window sample -- heading/overlay already recorded, nothing more needed yet
                    continue;
                }

                // the detection's "location" is the ORIGINAL Stage 1 peak pixel, not the Stage 2
                // re-crop center -- Stage 2 only refines heading/confidence, not screen position.
                // Mirrors TwoStagePipeline's known accepted inconsistency (arrow start = Stage 1
                // location, direction = Stage 2 output) -- fine here since we only need the ray.
                if (CameraRayCalculator.TryComputeWorldRay(
                        origImageCoord, preCropRegionRawX, preCropRegionRawY, preCropRegionSize,
                        cameraManager, rotationCorrection,
                        Camera.main.transform, out Vector3 worldDirection))
                {
                    // use the ACCUMULATED robust heading (whole confirmation window, including
                    // this pass's own just-recorded reading), not this pass's single raw reading.
                    // Falls back to the raw reading only if the accumulator somehow has zero usable readings.
                    Vector2? robustHeading = _headingAccumulator.ComputeFinalHeading(
                        out int survivingCount, out int outlierCount);

                    Vector2 finalDxDy = robustHeading ?? new Vector2(dx, dy);

                    Debug.Log($"[AlignmentPipeline DIAG] Robust heading: {_headingAccumulator.ReadingCount} " +
                              $"total reading(s), {survivingCount} surviving, {outlierCount} outlier(s) -- " +
                              $"final=({finalDxDy.x:F3},{finalDxDy.y:F3})");

                    detections.Add(new CvDetection(worldDirection, finalDxDy, confidence, peak.Value));

                    // overwrite the raw-reading entry just added above with the final robust
                    // heading, since the arrow should reflect the accumulated heading once a
                    // real match is being attempted, not the single-frame raw reading
                    detectionPixelPositions[detectionPixelPositions.Count - 1] =
                        new DetectionOverlayInfo(origImageCoord, finalDxDy);
                }
            }

            // FALLBACK: the final post-confirmation pass can legitimately find zero peaks (or
            // every peak fails edge re-verification/TryComputeWorldRay) despite the confirmation
            // window having just proven a real detection moments earlier. Without this, that
            // window's evidence would be silently discarded (tracker/accumulator reset regardless
            // of outcome) and no match applied. Falls back to the last recorded pixel location
            // from the window as the yaw-correction ray source, paired with the same robust heading.
            if (allowMatching && detections.Count == 0)
            {
                Vector2Int? fallbackPixel = _headingAccumulator.LastRecordedPixelLocation;

                if (fallbackPixel.HasValue &&
                    CameraRayCalculator.TryComputeWorldRay(
                        fallbackPixel.Value, preCropRegionRawX, preCropRegionRawY, preCropRegionSize,
                        cameraManager, rotationCorrection,
                        Camera.main.transform, out Vector3 fallbackWorldDirection))
                {
                    Vector2? fallbackHeading = _headingAccumulator.ComputeFinalHeading(
                        out int fallbackSurvivingCount, out int fallbackOutlierCount);

                    if (fallbackHeading.HasValue)
                    {
                        Debug.Log($"[AlignmentPipeline DIAG] Final pass found zero detections -- falling back to " +
                                  $"last recorded pixel location {fallbackPixel.Value} from the confirmation window " +
                                  $"({fallbackSurvivingCount} surviving heading reading(s)).");

                        // Confidence/Stage1PeakValue have no equivalent for a fallback detection
                        // (no fresh peak this pass) -- 0 is a neutral placeholder; neither field
                        // is consumed by matching logic, only debug diagnostics
                        detections.Add(new CvDetection(fallbackWorldDirection, fallbackHeading.Value, 0f, 0f));
                        detectionPixelPositions.Add(new DetectionOverlayInfo(fallbackPixel.Value, fallbackHeading.Value));
                    }
                }
            }

            if (!allowMatching)
            {
                // confirmation window sample -- no matching this attempt regardless of readings recorded
                return new List<DetectionMatchDiagnostics>();
            }

            // The retry-trigger check in RunSinglePass uses stage1FoundAnyPeaks
            // (the out param above), NOT this method's return value's Count --
            // that keeps "Stage 1 found nothing" cleanly distinct from "Stage 1
            // found peaks but every one failed to become a usable detection or
            // match a plane" (e.g. TryComputeWorldRay failing, or zero altitude
            // candidates), which should NOT trigger a resolution retry.
            List<Plane> candidatePlanes = GetRelevantCandidatePlanes();

            return AlignmentMatcher.MatchWithDiagnostics(
                detections, candidatePlanes,
                cvOverheadThresholdDegrees, cvNearHorizonThresholdDegrees, cvMidAltitudeHeadingThresholdDegrees,
                assumedPositionErrorMeters, minToleranceDegrees, maxToleranceDegrees,
                cvNearHorizonAssumedPositionErrorMeters, cvNearHorizonMinToleranceDegrees, cvNearHorizonMaxToleranceDegrees);
        }

        /// <summary>
        /// Re-verifies any peak found near the edge of the Stage 1 crop (the
        /// outer edgeMarginRatio, default 20%, of model-input space on any
        /// side), since false positives are apparently more likely there.
        /// <summary>
        /// For each edge-region peak, re-runs Stage 1 at the same crop
        /// size but re-centered on that peak (re-cropped from the same
        /// rotatedRgb buffer, no new CPU image acquisition), keeping the
        /// peak only if the re-centered attempt's peak COUNT matches the
        /// original exactly.
        ///
        /// Deliberately simplified: compares peak count only, not
        /// position/re-identification -- cheaper, at the accepted cost of
        /// being fooled by an unrelated coincidental peak elsewhere in the
        /// re-centered crop. The position-matching version would need to
        /// carefully reason about image-pixel vs. camera-pixel vs. Unity
        /// coordinate conventions, which this avoids.
        ///
        /// Only the specific failing edge peak(s) are removed -- other,
        /// non-edge peaks from the same attempt are kept untouched.
        /// </summary>
        private List<HeatmapPeakFinder.Peak> FilterEdgePeaksByReVerification(
            List<HeatmapPeakFinder.Peak> originalPeaks, NativeArray<byte> rotatedRgb, int imgW, int imgH,
            int stage1CropSize, CameraImageCropper.CropInfo stage1CropInfo)
        {
            if (originalPeaks.Count == 0)
                return originalPeaks;

            var result = new List<HeatmapPeakFinder.Peak>(originalPeaks.Count);

            float marginPixels = modelInputSize * edgeMarginRatio;

            foreach (HeatmapPeakFinder.Peak peak in originalPeaks)
            {
                float modelX = peak.HeatmapX * 4f;
                float modelY = peak.HeatmapY * 4f;

                bool nearEdge = modelX < marginPixels || modelX > (modelInputSize - marginPixels) ||
                                 modelY < marginPixels || modelY > (modelInputSize - marginPixels);

                if (!nearEdge)
                {
                    result.Add(peak);
                    continue;
                }

                // map back to the ORIGINAL (rotated, pre-crop) image space using the REAL CropInfo
                // for this attempt's actual crop -- the same space stage1CropX/Y live in
                Vector2 modelSpacePeak = new Vector2(modelX, modelY);
                Vector2Int origImageCoord = CameraImageCropper.MapModelCoordToOriginalImage(modelSpacePeak, stage1CropInfo);

                CameraImageCropper.ComputeCenteredCropRect(
                    imgW, imgH, origImageCoord.x, origImageCoord.y, stage1CropSize,
                    out int reCropX, out int reCropY);

                int reCheckPeakCount = RunStage1PeakCountOnly(rotatedRgb, imgW, imgH, reCropX, reCropY, stage1CropSize);

                if (reCheckPeakCount == originalPeaks.Count)
                {
                    result.Add(peak);
                }
                // else: discard -- re-centered re-check didn't reproduce the same peak count, likely an edge false positive
            }

            return result;
        }

        /// <summary>Runs Stage 1 purely for a peak COUNT, for edge-peak re-verification -- no detections/Stage 2/debug state, since this is an internal verification step.</summary>
        private int RunStage1PeakCountOnly(NativeArray<byte> rotatedRgb, int imgW, int imgH, int cropX, int cropY, int cropSize)
        {
            NativeArray<byte> rgb = CameraImageCropper.CropAndDownsampleRgb24(
                rotatedRgb, imgW, imgH, cropX, cropY, cropSize, modelInputSize, out _);

            Tensor<float> input = CameraImageCropper.ToNormalizedTensor(rgb, modelInputSize, modelInputSize);
            rgb.Dispose();

            _stage1Worker.Schedule(input);
            OnStage1Invoked?.Invoke();
            Tensor<float> heatmapGpu = _stage1Worker.PeekOutput() as Tensor<float>;
            Tensor<float> heatmap = heatmapGpu.ReadbackAndClone();
            input.Dispose();

            List<HeatmapPeakFinder.Peak> peaks = HeatmapPeakFinder.FindPeaks(heatmap, heatmapThreshold, minPeakSeparation);
            heatmap.Dispose();

            return peaks.Count;
        }


        private List<Plane> GetRelevantCandidatePlanes()
        {
            var result = new List<Plane>();

            if (PlaneManager.Instance == null)
                return result;

            foreach (Plane plane in PlaneManager.Instance.Planes)
            {
                if (PlaneFilter.IsRelevantAircraft(plane))
                {
                    result.Add(plane);
                }
            }

            return result;
        }

        /// <summary>
        /// Applies each match's yaw correction immediately (full snap, not
        /// smoothed) to cameraOffsetTransform's Y rotation only. If
        /// multiple matches occur in one pass, applied in order -- later
        /// matches further adjust yaw on top of earlier ones, accepted
        /// since multi-match passes are expected to be rare given altitude+
        /// heading matching already narrows to one candidate per detection.
        /// </summary>
        [Header("Smoothing")]
        [Tooltip("Duration for the camera offset's yaw correction to smoothly complete, in seconds, rather than snapping instantly.")]
        [SerializeField] private float yawSmoothingDurationSeconds = 0.25f;

        [Header("Gaze-Based Fallback Alignment")]
        [Tooltip("How often the camera's forward direction is sampled for gaze-hold tracking, in seconds.")]
        [SerializeField] private float gazeSampleIntervalSeconds = 0.1f;
        [Tooltip("Consecutive seconds the camera must stay within the dynamic angular velocity threshold before a gaze-based match is attempted at all.")]
        [SerializeField] private float gazeRequiredHoldSeconds = 3f;
        [Tooltip("Elevation-tolerance bounds for gaze-based altitude matching, in degrees. Deliberately WIDER than CV's tolerances -- not because position error differs (that's assumedPositionErrorMeters, shared with CV), but because pointing direction is a cruder proxy for plane position than a CV-detected pixel, so the heading tie-break should engage more readily.")]
        [SerializeField] private float gazeMinToleranceDegrees = 2f;
        [SerializeField] private float gazeMaxToleranceDegrees = 10f;

        [Header("Gaze Dynamic Velocity Threshold")]
        [Tooltip("Instead of a fixed 'held steady' threshold, computed per-sample from nearby candidates' own apparent angular speed (fastest sets the upper bound). This is the altitude search RANGE (+/- degrees around current altitude) used to find those candidates -- deliberately wide/generous, independent of the stricter matching tolerances, since it only needs a plausible upper bound.")]
        [SerializeField] private float gazeVelocityThresholdSearchRangeDegrees = 15f;
        [Tooltip("Floor on the dynamic velocity threshold, in case no candidates are found nearby.")]
        [SerializeField] private float gazeVelocityThresholdMinDegreesPerSecond = 0.5f;
        [Tooltip("Flat angular velocity headroom (deg/sec) added on top of the dynamic threshold -- reintroduced since real users aren't perfectly steady and a purely candidate-derived threshold with no slack rejected genuine holds too easily. Same default value the original flat-only threshold used.")]
        [SerializeField] private float gazeVelocityThresholdFlatToleranceDegreesPerSecond = 2f;

        [Header("Gaze Jitter Tolerance")]
        [Tooltip("Radius (degrees) around the most recent SLOW sample's direction. A single fast/jittery sample within this radius is tolerated (hold streak not reset, but that sample excluded from path-shape tracking) -- real users occasionally jitter briefly even while otherwise steady. Exceeding this radius while fast is treated as genuine re-aiming and resets the streak.")]
        [SerializeField] private float gazeJitterBufferRadiusDegrees = 10f;

        [Header("Gaze Altitude Regimes")]
        [Tooltip("Below this camera altitude, near-horizon confidence-gated matching applies (few candidates + sufficient pairwise altitude separation required) -- pure altitude matching is unreliable this low. Separate from the CV pipeline's own altitude threshold field.")]
        [SerializeField] private float gazeNearHorizonThresholdDegrees = 25f;
        [Tooltip("Above this camera altitude, path-shape comparison applies (the user's traced path vs. each candidate's own apparent path, since single-snapshot altitude matching is unreliable near-overhead). Separate from the CV pipeline's highAltitudeThresholdDegrees.")]
        [SerializeField] private float gazeOverheadThresholdDegrees = 60f;

        [Header("Gaze Near-Horizon Confidence Gating")]
        [Tooltip("Maximum altitude candidates near-horizon matching will still attempt to resolve -- more than this and confidence is too low to proceed.")]
        [SerializeField] private int gazeNearHorizonMaxCandidates = 3;
        [Tooltip("Required minimum pairwise altitude separation (degrees) between candidates AT the horizon (0 deg) -- scales down linearly toward gazeNearHorizonMinSeparationAtThresholdDegrees as altitude approaches gazeNearHorizonThresholdDegrees, since planes cluster more densely near the horizon.")]
        [SerializeField] private float gazeNearHorizonMinSeparationAtZeroDegrees = 12f;
        [Tooltip("Required minimum pairwise altitude separation (degrees) between candidates AT gazeNearHorizonThresholdDegrees (top of the near-horizon band) -- see gazeNearHorizonMinSeparationAtZeroDegrees.")]
        [SerializeField] private float gazeNearHorizonMinSeparationAtThresholdDegrees = 5f;

        /// <summary>
        /// Explicit alignment state -- all alignment-affecting logic
        /// branches on this. Starts BothActive (gaze and CV evaluate
        /// simultaneously). A successful GAZE match transitions to
        /// GazeLockedCvActive -- gaze stops evaluating from then on, but CV
        /// keeps running and can still find its own match. A successful CV
        /// match (from either state) transitions straight to Paused
        /// (_explicitlyPaused left false) -- both methods fully stop, since
        /// there's nothing left to improve. Reuses Paused rather than a
        /// distinct 4th state, since "fully locked" and "explicitly paused"
        /// have identical run-time behavior. _explicitlyPaused (see
        /// SetAlignmentPaused) distinguishes a real user-requested pause
        /// (sticky through app resume) from an implicit full-lock (which
        /// ResetAlignmentTracking can un-stick). OnApplicationPause(true)
        /// resets to BothActive unless _explicitlyPaused is set.
        /// </summary>
        public enum AlignmentState
        {
            BothActive,
            GazeLockedCvActive,
            Paused
        }

        /// <summary>Current alignment state. Read-only externally -- use SetAlignmentPaused(...) to pause/resume, or ResetAlignmentTracking() to re-arm both methods without touching the applied correction.</summary>
        public AlignmentState CurrentAlignmentState { get; private set; } = AlignmentState.BothActive;

        /// <summary>
        /// True specifically when Paused BECAUSE a real CV match locked it
        /// in (see ApplyMatches) -- as opposed to an explicit
        /// SetAlignmentPaused(true) call, or Paused not being reached at
        /// all. CurrentAlignmentState alone can't distinguish these two
        /// Paused causes -- this exists specifically so other
        /// scripts (e.g. SampledRegionOverlay, which should hide its CV
        /// debug overlay once CV has genuinely locked a match, but NOT
        /// during an unrelated explicit pause) can react to the CV-specific
        /// case without needing their own copy of this distinction.
        /// </summary>
        public bool IsLockedByCvMatch => CurrentAlignmentState == AlignmentState.Paused && !_explicitlyPaused;

        /// <summary>
        /// The state CurrentAlignmentState will return to when un-paused via
        /// SetAlignmentPaused(false) -- preserves whether we were
        /// GazeLockedCvActive or BothActive before pausing, rather than
        /// always resetting to BothActive on resume.
        /// </summary>
        private AlignmentState _stateBeforePause = AlignmentState.BothActive;

        /// <summary>
        /// True if pause was set EXPLICITLY via SetAlignmentPaused(true), as
        /// opposed to implicitly via OnApplicationPause. Per explicit project
        /// decision, an explicit pause takes priority over OS-level
        /// application resume -- OnApplicationPause(false) does NOT clear an
        /// explicit pause; only another SetAlignmentPaused(false) call does.
        /// </summary>
        private bool _explicitlyPaused;

        private Coroutine _yawSmoothingRoutine;
        private float _yawSmoothingStartValue;
        private float _yawSmoothingTargetValue;
        private float _yawSmoothingElapsed;

        private Coroutine _gazeRoutine;

        /// <summary>
        /// Pauses or resumes ALL alignment activity -- both the CV loop and
        /// gaze-hold evaluation stop entirely while paused (not just
        /// transform correction). Automatically restores whichever mode
        /// (BothActive/GazeLockedCvActive) was active on resume. Takes
        /// priority over OS-level app resume -- only a matching
        /// SetAlignmentPaused(false) call clears it.
        /// </summary>
        public void SetAlignmentPaused(bool paused)
        {
            if (paused)
            {
                if (CurrentAlignmentState != AlignmentState.Paused)
                {
                    _stateBeforePause = CurrentAlignmentState;
                }
                _explicitlyPaused = true;
                CurrentAlignmentState = AlignmentState.Paused;
            }
            else
            {
                _explicitlyPaused = false;
                CurrentAlignmentState = _stateBeforePause;
            }
        }

        /// <summary>
        /// DEBUG-ONLY: re-arms both gaze and CV as if neither had ever
        /// found a match (back to BothActive), WITHOUT touching
        /// cameraOffsetTransform's current rotation -- the applied yaw
        /// correction is left as-is. Overrides even a fully-locked Paused
        /// state; also clears _explicitlyPaused, since a debug reset is a
        /// stronger action than a normal pause/resume cycle. In-progress
        /// gaze hold-streak/CV confirmation-window data is deliberately
        /// NOT cleared -- stale samples will naturally get overwritten or
        /// expire as new ones arrive.
        /// </summary>
        public void ResetAlignmentTracking()
        {
            _explicitlyPaused = false;
            CurrentAlignmentState = AlignmentState.BothActive;
        }

        private void ApplyMatches(List<AlignmentMatch> matches)
        {
            if (cameraOffsetTransform == null)
                return;

            if (matches.Count > 0)
            {
                // a successful CV match fully locks alignment -- transitions to Paused
                // (_explicitlyPaused stays false, distinguishing this from a real user pause).
                // Can happen from either BothActive or GazeLockedCvActive; nothing evaluates
                // further until ResetAlignmentTracking() or a real SetAlignmentPaused(false).
                CurrentAlignmentState = AlignmentState.Paused;
            }
            foreach (AlignmentMatch match in matches)
            {
                // accumulate onto the CURRENT smoothing target (not the transform's live value,
                // which may be mid-animation) so multiple matches in quick succession compose correctly
                float currentTarget = _yawSmoothingRoutine != null
                    ? _yawSmoothingTargetValue
                    : cameraOffsetTransform.eulerAngles.y;

                StartYawSmoothing(currentTarget + match.YawCorrectionDegrees);

                // Trigger 1 for AeroDataBoxScheduler -- fires OnSelectedPlaneChanged. If multiple
                // matches are applied in one pass, the LAST one wins (same precedent as the yaw target above).
                if (PlaneManager.Instance != null)
                {
                    PlaneManager.Instance.SetSelectedPlane(match.MatchedPlane);
                }
            }
        }

        // --- Gaze-hold sample tracking ---
        private float _holdStreakSeconds;

        /// <summary>
        /// Direction (world space) of the MOST RECENT sample within the
        /// velocity threshold (not discarded as jitter) -- the jitter
        /// buffer's center, continuously updated as the user slowly pans
        /// (not fixed at the streak's start), so a legitimate slow
        /// sustained pan never drifts outside a stale buffer. Also what
        /// the NEXT sample's velocity is measured against, so a discarded
        /// jittery sample doesn't throw off the following reading.
        /// </summary>
        private Vector3? _lastSlowGazeSampleDirection;

        /// <summary>Direction (world space) at the START of the current hold streak.</summary>
        private Vector3? _holdStreakStartDirection;

        /// <summary>
        /// Direction (world space) closest to the MIDPOINT of the current
        /// hold streak's elapsed time so far -- used for the 3-point
        /// (start/mid/now) path-shape comparison near-overhead. Re-selected
        /// each sample as whichever recorded sample is currently closest to
        /// 50% of elapsed hold time, since the true midpoint isn't known in advance.
        /// </summary>
        private Vector3? _holdStreakMidDirection;
        private float _holdStreakMidDirectionElapsedAtCapture;

        /// <summary>
        /// Continuously tracks camera forward direction to detect a
        /// sustained "held steady, likely pointing at a plane" gesture, and
        /// attempts a gaze-based match once the hold requirement is met
        /// (see TryGazeBasedMatch's three regime strategies). Only
        /// evaluates/applies while CurrentAlignmentState == BothActive.
        ///
        /// "Held steady" is INSTANTANEOUS (sample-to-sample) angular
        /// velocity staying under a DYNAMIC threshold (see
        /// ComputeDynamicVelocityThreshold, from nearby candidates' own
        /// apparent angular speed, not a fixed constant). Not cumulative
        /// drift from a fixed anchor -- deliberately allows a slow,
        /// sustained pan (tracking a moving plane) to keep counting as
        /// "held steady" indefinitely.
        /// </summary>
        private IEnumerator GazeAlignmentRoutine()
        {
            while (true)
            {
                yield return new WaitForSeconds(gazeSampleIntervalSeconds);

                var gazeState = new GazeDebugState
                {
                    RequiredHoldSeconds = gazeRequiredHoldSeconds
                };

                if (CurrentAlignmentState != AlignmentState.BothActive)
                {
                    // also stops once GazeLockedCvActive (gaze found its own match, never
                    // re-evaluates unless ResetAlignmentTracking runs), not just Paused
                    ResetGazeHoldStreak();
                    gazeState.GazeActiveThisSample = false;
                    LastGazeState = gazeState;
                    continue;
                }

                if (Camera.main == null)
                {
                    gazeState.GazeActiveThisSample = false;
                    LastGazeState = gazeState;
                    continue;
                }

                float pitchDegrees = GetSignedCameraPitchDegrees();
                Vector3 currentDirection = Camera.main.transform.forward;

                gazeState.GazeActiveThisSample = true;
                gazeState.CameraPitchDegrees = pitchDegrees;

                // below horizon -- not a plausible "pointing at a plane" gesture; reset entirely
                if (pitchDegrees < minimumAltitudeThresholdDegrees)
                {
                    ResetGazeHoldStreak();
                    LastGazeState = gazeState; // HoldStreakSeconds stays 0 (default), WithinVelocityThreshold stays false (default)
                    continue;
                }

                float dynamicVelocityThreshold = ComputeDynamicVelocityThreshold(pitchDegrees);
                gazeState.AngularVelocityThresholdDegreesPerSecond = dynamicVelocityThreshold;

                if (!_lastSlowGazeSampleDirection.HasValue)
                {
                    // First sample after a reset -- nothing to compare
                    // against yet, just record it and start the streak.
                    _lastSlowGazeSampleDirection = currentDirection;
                    _holdStreakStartDirection = currentDirection;
                    _holdStreakMidDirection = currentDirection;
                    _holdStreakMidDirectionElapsedAtCapture = 0f;
                    _holdStreakSeconds = 0f;

                    LastGazeState = gazeState;
                    continue;
                }

                // Velocity is measured against the last SLOW sample (not
                // simply "the previous sample"), so a single discarded
                // jittery sample doesn't itself throw off the NEXT sample's
                // velocity reading -- see _lastSlowGazeSampleDirection remarks.
                float angleDelta = Vector3.Angle(_lastSlowGazeSampleDirection.Value, currentDirection);
                float angularVelocityDegPerSec = angleDelta / gazeSampleIntervalSeconds;

                gazeState.AngularVelocityDegreesPerSecond = angularVelocityDegPerSec;

                bool updatePathTracking;

                if (angularVelocityDegPerSec <= dynamicVelocityThreshold)
                {
                    // genuinely slow -- normal case
                    _holdStreakSeconds += gazeSampleIntervalSeconds;
                    gazeState.WithinVelocityThreshold = true;
                    _lastSlowGazeSampleDirection = currentDirection;
                    updatePathTracking = true;
                }
                else
                {
                    // too fast -- check the jitter buffer before deciding this is genuine re-aiming
                    float distanceFromBufferCenter = Vector3.Angle(_lastSlowGazeSampleDirection.Value, currentDirection);

                    if (distanceFromBufferCenter <= gazeJitterBufferRadiusDegrees)
                    {
                        // forgivable jitter -- streak stays alive, but this sample is EXCLUDED from
                        // path-shape tracking and does NOT become the new buffer center (only
                        // genuinely slow samples update it)
                        //
                        // BUG FIX: this sample WAS too fast -- WithinVelocityThreshold must report
                        // that truthfully, or the debug display shows "SLOW ENOUGH" for a fast
                        // sample. JitterForgiven separately communicates "fast, but streak survived".
                        _holdStreakSeconds += gazeSampleIntervalSeconds;
                        gazeState.WithinVelocityThreshold = false;
                        gazeState.JitterForgiven = true;
                        updatePathTracking = false;
                    }
                    else
                    {
                        // exited the buffer while fast -- genuine re-aiming, not jitter. Reset the streak.
                        _holdStreakStartDirection = currentDirection;
                        _holdStreakMidDirection = currentDirection;
                        _holdStreakMidDirectionElapsedAtCapture = 0f;
                        _holdStreakSeconds = 0f;
                        _lastSlowGazeSampleDirection = currentDirection;
                        gazeState.WithinVelocityThreshold = false;
                        updatePathTracking = true; // reset path tracking to the new starting point
                    }
                }

                if (updatePathTracking)
                {
                    // re-select whichever sample is closest to the streak's 50% elapsed-time mark
                    // as "mid" -- the true midpoint isn't known until the streak's final length is known
                    float targetMidElapsed = _holdStreakSeconds / 2f;
                    if (Mathf.Abs(_holdStreakSeconds - targetMidElapsed) <= Mathf.Abs(_holdStreakMidDirectionElapsedAtCapture - targetMidElapsed))
                    {
                        _holdStreakMidDirection = currentDirection;
                        _holdStreakMidDirectionElapsedAtCapture = _holdStreakSeconds;
                    }
                }

                gazeState.HoldStreakSeconds = _holdStreakSeconds;

                if (_holdStreakSeconds >= gazeRequiredHoldSeconds)
                {
                    gazeState.HoldThresholdReached = true;
                    TryGazeBasedMatch(
                        currentDirection, _holdStreakStartDirection.Value, _holdStreakMidDirection.Value,
                        pitchDegrees, gazeState);
                }

                LastGazeState = gazeState;
            }
        }

        private void ResetGazeHoldStreak()
        {
            _lastSlowGazeSampleDirection = null;
            _holdStreakStartDirection = null;
            _holdStreakMidDirection = null;
            _holdStreakMidDirectionElapsedAtCapture = 0f;
            _holdStreakSeconds = 0f;
        }

        /// <summary>
        /// Dynamic "held steady" velocity threshold for this sample: finds
        /// candidates within gazeVelocityThresholdSearchRangeDegrees of the
        /// camera's current altitude (wide, generous range -- independent
        /// of stricter matching tolerances), computes each one's apparent
        /// angular speed, and takes the fastest as the dynamic component
        /// (floored at gazeVelocityThresholdMinDegreesPerSecond if none
        /// nearby). A flat tolerance is then added on top -- real users
        /// aren't perfectly steady, and a purely candidate-derived
        /// threshold with no slack rejected genuine holds too easily.
        /// </summary>
        private float ComputeDynamicVelocityThreshold(float cameraPitchDegrees)
        {
            float fastestAngularSpeed = 0f;

            foreach (Plane plane in GetRelevantCandidatePlanes())
            {
                if (plane.LocalState == null || plane.LocalState.HeadingSource == HeadingSource.Unavailable)
                    continue;

                Vector3 predictedPosition = plane.GetPredictedPosition();
                float distanceMeters = predictedPosition.magnitude;
                if (distanceMeters < 1f)
                    continue;

                float planeElevation = SkyMath.ElevationDegrees(predictedPosition);
                if (Mathf.Abs(planeElevation - cameraPitchDegrees) > gazeVelocityThresholdSearchRangeDegrees)
                    continue;

                float angularSpeed = SkyMath.AngularSpeedDegreesPerSecond(
                    predictedPosition, plane.LocalState.HeadingDirection,
                    plane.LocalState.SpeedMetersPerSecond, distanceMeters);

                if (angularSpeed > fastestAngularSpeed)
                {
                    fastestAngularSpeed = angularSpeed;
                }
            }

            // flat tolerance added ON TOP of the dynamic threshold (not just a floor) -- real users
            // aren't perfectly steady, and zero slack rejected genuine holds on slight drift
            float dynamicThreshold = Mathf.Max(fastestAngularSpeed, gazeVelocityThresholdMinDegreesPerSecond);
            return dynamicThreshold + gazeVelocityThresholdFlatToleranceDegreesPerSecond;
        }

        /// <summary>
        /// Attempts a gaze-based match once the hold requirement is met,
        /// dispatching to one of three altitude-regime strategies (a single
        /// altitude+heading approach is unreliable across the full range):
        ///   - Below gazeNearHorizonThresholdDegrees: TryNearHorizonMatch --
        ///     confidence-gated on candidate count and pairwise altitude
        ///     separation (pure altitude matching unreliable this low).
        ///   - Between the two thresholds: TryMidAltitudeMatch -- the
        ///     original altitude-first, apparent-heading-tie-break approach.
        ///   - Above gazeOverheadThresholdDegrees: TryOverheadMatch --
        ///     path-shape comparison (start/mid/now) instead of a single
        ///     altitude snapshot, since altitude is unreliable near zenith.
        /// All three converge on the same final step: ApplyGazeMatch.
        /// </summary>
        private void TryGazeBasedMatch(
            Vector3 currentDirection, Vector3 holdStartDirection, Vector3 holdMidDirection,
            float cameraElevationDegrees, GazeDebugState gazeState)
        {
            if (cameraOffsetTransform == null)
                return;

            (Plane matched, GazeMatchMethod method) result;

            if (cameraElevationDegrees < gazeNearHorizonThresholdDegrees)
            {
                result = TryNearHorizonMatch(cameraElevationDegrees, gazeState);
            }
            else if (cameraElevationDegrees > gazeOverheadThresholdDegrees)
            {
                result = TryOverheadMatch(currentDirection, holdStartDirection, holdMidDirection, gazeState);
            }
            else
            {
                result = TryMidAltitudeMatch(currentDirection, holdStartDirection, cameraElevationDegrees, gazeState);
            }

            if (result.matched == null)
                return; // regime-specific method already reset gazeState's match fields

            ApplyGazeMatch(currentDirection, result.matched, result.method, gazeState);
        }

        /// <summary>
        /// Mid-altitude regime (unchanged from the original implementation):
        /// altitude criterion first (same distance-scaled tolerance as CV
        /// matching), apparent-heading tie-break if multiple candidates
        /// remain (comparing the camera's own drift direction -- start-of-
        /// hold to now -- against each candidate's true apparent heading).
        /// </summary>
        private (Plane matched, GazeMatchMethod method) TryMidAltitudeMatch(
            Vector3 currentDirection, Vector3 holdStartDirection, float cameraElevationDegrees, GazeDebugState gazeState)
        {
            List<Plane> candidates = GetRelevantCandidatePlanes();
            var altitudeCandidates = new List<Plane>();

            foreach (Plane plane in candidates)
            {
                if (plane.LocalState == null)
                    continue;

                Vector3 predictedPosition = plane.GetPredictedPosition();
                float distanceMeters = predictedPosition.magnitude;
                if (distanceMeters < 1f)
                    continue;

                float planeElevation = SkyMath.ElevationDegrees(predictedPosition);
                float toleranceDegrees = Mathf.Clamp(
                    Mathf.Atan(assumedPositionErrorMeters / distanceMeters) * Mathf.Rad2Deg,
                    gazeMinToleranceDegrees, gazeMaxToleranceDegrees);

                if (Mathf.Abs(planeElevation - cameraElevationDegrees) <= toleranceDegrees)
                {
                    altitudeCandidates.Add(plane);
                }
            }

            gazeState.AltitudeCandidateCount = altitudeCandidates.Count;

            if (altitudeCandidates.Count == 0)
            {
                ResetGazeMatchFields(gazeState);
                return (null, GazeMatchMethod.None);
            }

            if (altitudeCandidates.Count == 1)
            {
                Plane onlyMatch = altitudeCandidates[0];
                float planeElevation = SkyMath.ElevationDegrees(onlyMatch.GetPredictedPosition());

                gazeState.LastMatchRegime = "Mid-Altitude";
                gazeState.LastMatchCameraElevationDegrees = cameraElevationDegrees;
                gazeState.LastMatchPlaneElevationDegrees = planeElevation;
                gazeState.LastMatchAltitudeErrorDegrees = Mathf.Abs(planeElevation - cameraElevationDegrees);
                gazeState.LastMatchHeadingCriterionUsed = false;

                return (onlyMatch, GazeMatchMethod.AltitudeAlone);
            }

            Vector3 driftDirection3D = currentDirection - holdStartDirection;
            if (driftDirection3D.sqrMagnitude < 1e-8f)
            {
                ResetGazeMatchFields(gazeState);
                return (null, GazeMatchMethod.None); // no discernible drift direction -- can't tie-break, wait for more motion
            }

            Vector2 gazeApparentHeading = SkyMath.ApparentHeading2D(currentDirection, driftDirection3D.normalized);

            Plane best = null;
            float bestSimilarity = float.NegativeInfinity;

            foreach (Plane plane in altitudeCandidates)
            {
                if (plane.LocalState.HeadingSource == HeadingSource.Unavailable)
                    continue;

                Vector2 candidateApparentHeading = SkyMath.ApparentHeading2D(
                    plane.GetPredictedPosition(), plane.LocalState.HeadingDirection);

                float similarity = Vector2.Dot(gazeApparentHeading.normalized, candidateApparentHeading.normalized);

                if (similarity > bestSimilarity)
                {
                    bestSimilarity = similarity;
                    best = plane;
                }
            }

            if (best == null)
            {
                ResetGazeMatchFields(gazeState);
                return (null, GazeMatchMethod.None); // no candidate had a usable heading to compare against
            }

            float bestPlaneElevation = SkyMath.ElevationDegrees(best.GetPredictedPosition());

            gazeState.LastMatchRegime = "Mid-Altitude";
            gazeState.LastMatchCameraElevationDegrees = cameraElevationDegrees;
            gazeState.LastMatchPlaneElevationDegrees = bestPlaneElevation;
            gazeState.LastMatchAltitudeErrorDegrees = Mathf.Abs(bestPlaneElevation - cameraElevationDegrees);
            gazeState.LastMatchHeadingCriterionUsed = true;
            gazeState.LastMatchHeadingSimilarity = bestSimilarity;

            return (best, GazeMatchMethod.AltitudeAndHeading);
        }

        /// <summary>
        /// Near-horizon regime: pure altitude matching is unreliable this
        /// low (candidates cluster densely), so this is CONFIDENCE-GATED
        /// rather than tie-broken by heading:
        ///   1. Find candidates within the (wide, gaze-specific) tolerance of camera altitude.
        ///   2. More than gazeNearHorizonMaxCandidates -> decline, too ambiguous.
        ///   3. Check every pair's altitude separation against a required
        ///      minimum that scales with proximity to the horizon (denser
        ///      clustering near 0 deg needs larger separation -- see
        ///      RequiredNearHorizonSeparationDegrees). Any pair too close -> decline.
        ///   4. Otherwise pick the candidate closest in altitude to the camera.
        /// </summary>
        private (Plane matched, GazeMatchMethod method) TryNearHorizonMatch(float cameraElevationDegrees, GazeDebugState gazeState)
        {
            var candidates = new List<(Plane plane, float elevation)>();

            foreach (Plane plane in GetRelevantCandidatePlanes())
            {
                if (plane.LocalState == null)
                    continue;

                Vector3 predictedPosition = plane.GetPredictedPosition();
                float distanceMeters = predictedPosition.magnitude;
                if (distanceMeters < 1f)
                    continue;

                float planeElevation = SkyMath.ElevationDegrees(predictedPosition);
                float toleranceDegrees = Mathf.Clamp(
                    Mathf.Atan(assumedPositionErrorMeters / distanceMeters) * Mathf.Rad2Deg,
                    gazeMinToleranceDegrees, gazeMaxToleranceDegrees);

                if (Mathf.Abs(planeElevation - cameraElevationDegrees) <= toleranceDegrees)
                {
                    candidates.Add((plane, planeElevation));
                }
            }

            gazeState.AltitudeCandidateCount = candidates.Count;

            if (candidates.Count == 0)
            {
                ResetGazeMatchFields(gazeState);
                return (null, GazeMatchMethod.None);
            }

            if (candidates.Count == 1)
            {
                gazeState.LastMatchRegime = "Near-Horizon";
                gazeState.LastMatchCameraElevationDegrees = cameraElevationDegrees;
                gazeState.LastMatchPlaneElevationDegrees = candidates[0].elevation;
                gazeState.LastMatchAltitudeErrorDegrees = Mathf.Abs(candidates[0].elevation - cameraElevationDegrees);
                gazeState.LastMatchHeadingCriterionUsed = false;
                gazeState.LastMatchNearHorizonMinSeparationDegrees = null; // only one candidate -- no pairwise separation to report

                return (candidates[0].plane, GazeMatchMethod.AltitudeAlone);
            }

            if (candidates.Count > gazeNearHorizonMaxCandidates)
            {
                // too many candidates near the horizon -- confidence too low
                ResetGazeMatchFields(gazeState);
                return (null, GazeMatchMethod.None);
            }

            // check every pair's separation against the altitude-scaled required minimum -- if
            // ANY pair is too close, decline entirely. Also tracks the minimum found, for the report.
            float minSeparationFound = float.PositiveInfinity;

            for (int i = 0; i < candidates.Count; i++)
            {
                for (int j = i + 1; j < candidates.Count; j++)
                {
                    float separation = Mathf.Abs(candidates[i].elevation - candidates[j].elevation);
                    minSeparationFound = Mathf.Min(minSeparationFound, separation);

                    // required separation evaluated at the LOWER of the pair's altitudes -- density
                    // increases toward the horizon, so the stricter (larger) nearby requirement governs
                    float lowerElevation = Mathf.Min(candidates[i].elevation, candidates[j].elevation);
                    float requiredSeparation = RequiredNearHorizonSeparationDegrees(lowerElevation);

                    if (separation < requiredSeparation)
                    {
                        ResetGazeMatchFields(gazeState);
                        return (null, GazeMatchMethod.None);
                    }
                }
            }

            // confidence checks passed -- pick the candidate closest in altitude to the camera
            Plane closest = candidates[0].plane;
            float closestElevation = candidates[0].elevation;
            float closestDelta = Mathf.Abs(candidates[0].elevation - cameraElevationDegrees);

            for (int i = 1; i < candidates.Count; i++)
            {
                float delta = Mathf.Abs(candidates[i].elevation - cameraElevationDegrees);
                if (delta < closestDelta)
                {
                    closestDelta = delta;
                    closest = candidates[i].plane;
                    closestElevation = candidates[i].elevation;
                }
            }

            gazeState.LastMatchRegime = "Near-Horizon";
            gazeState.LastMatchCameraElevationDegrees = cameraElevationDegrees;
            gazeState.LastMatchPlaneElevationDegrees = closestElevation;
            gazeState.LastMatchAltitudeErrorDegrees = closestDelta;
            gazeState.LastMatchHeadingCriterionUsed = false;
            gazeState.LastMatchNearHorizonMinSeparationDegrees = minSeparationFound;

            return (closest, GazeMatchMethod.AltitudeAlone);
        }

        /// <summary>
        /// Required minimum pairwise altitude separation (degrees) for
        /// near-horizon confidence, linearly interpolated between
        /// gazeNearHorizonMinSeparationAtZeroDegrees (0 deg) and
        /// gazeNearHorizonMinSeparationAtThresholdDegrees
        /// (gazeNearHorizonThresholdDegrees) -- planes cluster more densely
        /// near the horizon, so more separation is needed to be confident.
        /// </summary>
        private float RequiredNearHorizonSeparationDegrees(float elevationDegrees)
        {
            float t = Mathf.Clamp01(elevationDegrees / Mathf.Max(gazeNearHorizonThresholdDegrees, 0.001f));
            return Mathf.Lerp(gazeNearHorizonMinSeparationAtZeroDegrees, gazeNearHorizonMinSeparationAtThresholdDegrees, t);
        }

        /// <summary>
        /// Near-overhead regime: pure altitude-snapshot matching is
        /// unreliable here (small position errors produce large elevation
        /// swings near zenith), so this compares the SHAPE of the path
        /// traced by the camera (3 points: hold-start, hold-mid, now)
        /// against each candidate's own apparent path over roughly the
        /// same interval -- both altitude trend and apparent heading
        /// (start->mid vs mid->now vs. the candidate's current apparent
        /// heading), rather than a single altitude comparison.
        ///
        /// Candidates are drawn from ALL relevant planes (not altitude-
        /// filtered first, unlike the other regimes) since altitude itself
        /// is unreliable here -- path-shape similarity is the primary signal.
        /// </summary>
        private (Plane matched, GazeMatchMethod method) TryOverheadMatch(
            Vector3 currentDirection, Vector3 holdStartDirection, Vector3 holdMidDirection, GazeDebugState gazeState)
        {
            // camera's own apparent path shape: two segment directions (start->mid, mid->now),
            // projected into the same basis SkyMath.ApparentHeading2D uses, for direct comparability
            Vector3 segment1 = holdMidDirection - holdStartDirection;
            Vector3 segment2 = currentDirection - holdMidDirection;

            if (segment1.sqrMagnitude < 1e-8f || segment2.sqrMagnitude < 1e-8f)
            {
                ResetGazeMatchFields(gazeState);
                return (null, GazeMatchMethod.None); // not enough discernible motion yet to compare a path shape
            }

            Vector2 apparentSegment1 = SkyMath.ApparentHeading2D(currentDirection, segment1.normalized);
            Vector2 apparentSegment2 = SkyMath.ApparentHeading2D(currentDirection, segment2.normalized);

            List<Plane> candidates = GetRelevantCandidatePlanes();
            gazeState.AltitudeCandidateCount = candidates.Count; // repurposed as "total candidates considered" -- this regime doesn't altitude-filter first

            Plane best = null;
            float bestScore = float.NegativeInfinity;

            foreach (Plane plane in candidates)
            {
                if (plane.LocalState == null || plane.LocalState.HeadingSource == HeadingSource.Unavailable)
                    continue;

                Vector3 predictedPosition = plane.GetPredictedPosition();
                if (predictedPosition.magnitude < 1f)
                    continue;

                Vector2 candidateApparentHeading = SkyMath.ApparentHeading2D(predictedPosition, plane.LocalState.HeadingDirection);
                if (candidateApparentHeading.sqrMagnitude < 1e-8f)
                    continue; // candidate has no discernible apparent motion either -- can't compare shape

                // path-shape score: how well BOTH traced segments agree with the candidate's
                // single apparent heading -- a consistent match on both scores higher than agreeing
                // with only one (which would suggest a recent tracking switch or jitter)
                float similarity1 = Vector2.Dot(apparentSegment1.normalized, candidateApparentHeading.normalized);
                float similarity2 = Vector2.Dot(apparentSegment2.normalized, candidateApparentHeading.normalized);
                float score = Mathf.Min(similarity1, similarity2); // worst-of-two -- both segments must agree, not just one

                if (score > bestScore)
                {
                    bestScore = score;
                    best = plane;
                }
            }

            if (best == null)
            {
                ResetGazeMatchFields(gazeState);
                return (null, GazeMatchMethod.None);
            }

            float bestPlaneElevation = SkyMath.ElevationDegrees(best.GetPredictedPosition());
            float cameraElevationForReport = SkyMath.ElevationDegrees(currentDirection);

            gazeState.LastMatchRegime = "Overhead";
            gazeState.LastMatchCameraElevationDegrees = cameraElevationForReport;
            gazeState.LastMatchPlaneElevationDegrees = bestPlaneElevation;
            // altitude isn't a gating criterion here (candidates aren't altitude-filtered), but the
            // error is still reported for context against the other regimes' reports
            gazeState.LastMatchAltitudeErrorDegrees = Mathf.Abs(bestPlaneElevation - cameraElevationForReport);
            gazeState.LastMatchHeadingCriterionUsed = true;
            gazeState.LastMatchHeadingSimilarity = bestScore;
            gazeState.LastMatchNearHorizonMinSeparationDegrees = null;

            return (best, GazeMatchMethod.AltitudeAndHeading); // reuses this enum value to mean "path-shape resolved" for display
        }

        private static void ResetGazeMatchFields(GazeDebugState gazeState)
        {
            gazeState.LastMatchMethod = GazeMatchMethod.None;
            gazeState.MatchedPlaneIcao24 = null;
            gazeState.MatchedPlaneCallsign = null;
        }

        /// <summary>
        /// Shared final step for all three regime strategies: computes the
        /// horizontal-only yaw correction from the camera's current
        /// direction to the matched plane's PREDICTED position, and
        /// applies it via the same smoothing mechanism as CV corrections.
        /// </summary>
        private void ApplyGazeMatch(Vector3 currentDirection, Plane matched, GazeMatchMethod method, GazeDebugState gazeState)
        {
            Vector3 matchedPredictedPosition = matched.GetPredictedPosition();

            Vector3 flatCurrent = new Vector3(currentDirection.x, 0f, currentDirection.z);
            Vector3 flatTrue = new Vector3(matchedPredictedPosition.x, 0f, matchedPredictedPosition.z);
            if (flatCurrent.sqrMagnitude < 1e-8f || flatTrue.sqrMagnitude < 1e-8f)
            {
                ResetGazeMatchFields(gazeState);
                return; // degenerate horizontal bearing (camera or plane straight up/down) -- can't compute a yaw correction
            }

            float yawCorrectionDegrees = Vector3.SignedAngle(flatCurrent, flatTrue, Vector3.up);

            float currentTarget = _yawSmoothingRoutine != null
                ? _yawSmoothingTargetValue
                : cameraOffsetTransform.eulerAngles.y;

            StartYawSmoothing(currentTarget + yawCorrectionDegrees);

            // Trigger 1 for AeroDataBoxScheduler -- fires OnSelectedPlaneChanged
            if (PlaneManager.Instance != null)
            {
                PlaneManager.Instance.SetSelectedPlane(matched);
            }

            gazeState.LastMatchMethod = method;
            gazeState.MatchedPlaneIcao24 = matched.Icao24;
            gazeState.MatchedPlaneCallsign = matched.OpenSky?.Callsign;
            gazeState.LastYawCorrectionDegrees = yawCorrectionDegrees;

            // build the PERSISTENT match report (only overwritten on a new match, unlike
            // GazeDebugState which is overwritten every sample), so the reasoning stays readable
            LastGazeMatchReport = new GazeMatchReport
            {
                Timestamp = DateTimeOffset.UtcNow,
                Regime = gazeState.LastMatchRegime,
                Method = method,
                MatchedPlaneIcao24 = matched.Icao24,
                MatchedPlaneCallsign = matched.OpenSky?.Callsign,
                CameraElevationDegrees = gazeState.LastMatchCameraElevationDegrees,
                PlaneElevationDegrees = gazeState.LastMatchPlaneElevationDegrees,
                AltitudeErrorDegrees = gazeState.LastMatchAltitudeErrorDegrees,
                AltitudeCandidateCount = gazeState.AltitudeCandidateCount,
                HeadingCriterionUsed = gazeState.LastMatchHeadingCriterionUsed,
                HeadingSimilarity = gazeState.LastMatchHeadingSimilarity,
                // acos is only valid for [-1,1] -- clamp defensively against float rounding
                HeadingErrorDegrees = gazeState.LastMatchHeadingCriterionUsed
                    ? Mathf.Acos(Mathf.Clamp(gazeState.LastMatchHeadingSimilarity, -1f, 1f)) * Mathf.Rad2Deg
                    : 0f,
                NearHorizonMinSeparationDegrees = gazeState.LastMatchNearHorizonMinSeparationDegrees,
                YawCorrectionDegrees = yawCorrectionDegrees
            };

            // a successful gaze match locks gaze itself off (stops evaluating -- see
            // GazeAlignmentRoutine's state check) but leaves CV free to keep running and override later
            if (CurrentAlignmentState == AlignmentState.BothActive)
            {
                CurrentAlignmentState = AlignmentState.GazeLockedCvActive;
            }
        }

        /// <summary>
        /// OnApplicationPause(true) resets to GazeBased-equivalent
        /// (GazeLockedCvActive), matching the old compass-fallback behavior
        /// -- a CV match's confidence shouldn't be assumed to hold after an
        /// arbitrary background period. OnApplicationPause(false) does NOT
        /// clear an EXPLICIT pause set via SetAlignmentPaused(true) --
        /// explicit pause takes priority; only a matching
        /// SetAlignmentPaused(false) call clears it.
        /// </summary>
        private void OnApplicationPause(bool pauseStatus)
        {
            if (pauseStatus && !_explicitlyPaused)
            {
                if (CurrentAlignmentState != AlignmentState.BothActive)
                {
                    CurrentAlignmentState = AlignmentState.GazeLockedCvActive;
                    _stateBeforePause = AlignmentState.GazeLockedCvActive;
                }
            }
        }

        /// <summary>
        /// (Re)starts smoothing the camera offset's yaw toward targetYaw
        /// over yawSmoothingDurationSeconds. If already in progress,
        /// RETARGETS it (current in-flight value as the new start, timer
        /// restarted) rather than stacking a second coroutine -- avoids
        /// overlapping animations fighting over the same transform.
        /// </summary>
        private void StartYawSmoothing(float targetYaw)
        {
            _yawSmoothingStartValue = cameraOffsetTransform.eulerAngles.y;
            _yawSmoothingTargetValue = targetYaw;
            _yawSmoothingElapsed = 0f;

            if (_yawSmoothingRoutine == null)
            {
                _yawSmoothingRoutine = StartCoroutine(YawSmoothingRoutine());
            }
        }

        private IEnumerator YawSmoothingRoutine()
        {
            while (_yawSmoothingElapsed < yawSmoothingDurationSeconds)
            {
                _yawSmoothingElapsed += Time.deltaTime;
                float t = Mathf.Clamp01(_yawSmoothingElapsed / yawSmoothingDurationSeconds);

                // LerpAngle handles wraparound correctly (e.g. 350->10 deg takes the short path)
                float currentYaw = Mathf.LerpAngle(_yawSmoothingStartValue, _yawSmoothingTargetValue, t);

                Vector3 euler = cameraOffsetTransform.eulerAngles;
                cameraOffsetTransform.eulerAngles = new Vector3(euler.x, currentYaw, euler.z);

                yield return null;
            }

            // ensure we land exactly on target (loop can exit with t<1 skipped on overshoot, or minor float error)
            Vector3 finalEuler = cameraOffsetTransform.eulerAngles;
            cameraOffsetTransform.eulerAngles = new Vector3(finalEuler.x, _yawSmoothingTargetValue, finalEuler.z);

            _yawSmoothingRoutine = null;
        }

        /// <summary>
        /// Signed camera pitch, -90 (down) to +90 (up), 0=horizon. Derived
        /// from Camera.main's live transform -- pitch/roll are assumed
        /// accurate (gravity-aligned sensors) and aren't corrected by this
        /// pipeline, so reading live transform pitch is safe (no circular
        /// dependency on the yaw correction this pipeline applies).
        ///
        /// Public so other scripts (e.g. AlignmentDebugDisplay's reset
        /// button) can read a LIVE pitch regardless of alignment state,
        /// since LastPassDebugState.CameraPitchDegrees goes stale while
        /// Paused (RunSinglePass doesn't run then).
        /// </summary>
        public float GetSignedCameraPitchDegrees()
        {
            if (Camera.main == null)
                return -90f; // no camera yet -- treat as "below horizon" to safely skip

            float rawX = Camera.main.transform.eulerAngles.x;

            // eulerAngles.x is [0,360); convert to signed [-90,90] (values > 180 = wrapped negative)
            float signed = rawX > 180f ? rawX - 360f : rawX;
            return -signed; // eulerAngles.x increases when tilting DOWN; flip so positive = looking up
        }

        /// <summary>
        /// The sampled region's rectangle within the ROTATED FULL CAMERA
        /// FRAME, for debug overlay. Maps both corners through: (1)
        /// CameraRayCalculator's verified inverse rotation to raw full-
        /// sensor space, then (2) forward rotation to rotated full-frame
        /// space. Uses min/max of both mapped corners (not assumed order)
        /// to guard against 90-degree rotations swapping which corner is "top-left".
        /// </summary>
        private RectInt MapSampledRegionToRotatedFullFrame(
            int cropX, int cropY, int cropSize,
            int preCropRegionRawX, int preCropRegionRawY, int preCropRegionSize,
            int rawFullWidth, int rawFullHeight)
        {
            Vector2 corner1Raw = CameraRayCalculator.MapRotatedCroppedPixelToRawSensorPixel(
                new Vector2(cropX, cropY), preCropRegionRawX, preCropRegionRawY, preCropRegionSize, rotationCorrection);
            Vector2 corner2Raw = CameraRayCalculator.MapRotatedCroppedPixelToRawSensorPixel(
                new Vector2(cropX + cropSize, cropY + cropSize), preCropRegionRawX, preCropRegionRawY, preCropRegionSize, rotationCorrection);

            Vector2Int corner1Full = MapRawFullSensorPixelToRotatedFullFrame(corner1Raw, rawFullWidth, rawFullHeight);
            Vector2Int corner2Full = MapRawFullSensorPixelToRotatedFullFrame(corner2Raw, rawFullWidth, rawFullHeight);

            int xMin = Mathf.Min(corner1Full.x, corner2Full.x);
            int yMin = Mathf.Min(corner1Full.y, corner2Full.y);
            int xMax = Mathf.Max(corner1Full.x, corner2Full.x);
            int yMax = Mathf.Max(corner1Full.y, corner2Full.y);

            return new RectInt(xMin, yMin, xMax - xMin, yMax - yMin);
        }

        /// <summary>The rotated FULL FRAME's dimensions -- what RotateRgb24 would produce on the entire raw CPU image, not just our pre-crop sub-region. 90-degree rotations swap width/height; 180/None don't.</summary>
        private Vector2Int GetRotatedFullFrameDimensions(int rawFullWidth, int rawFullHeight)
        {
            bool swapDims = rotationCorrection == CameraImageCropper.RotationCorrection.Rotate90Clockwise ||
                             rotationCorrection == CameraImageCropper.RotationCorrection.Rotate90CounterClockwise;

            return swapDims
                ? new Vector2Int(rawFullHeight, rawFullWidth)
                : new Vector2Int(rawFullWidth, rawFullHeight);
        }

        /// <summary>Wrapper around CameraRayCalculator's verified inverse-rotation mapping, for a pixel already within the sampled (pre-crop) region.</summary>
        private Vector2 MapRotatedPreCropPixelToRawFullSensorPixel(
            Vector2Int pixelInRotatedPreCrop, int preCropRegionRawX, int preCropRegionRawY, int preCropRegionSize)
        {
            return CameraRayCalculator.MapRotatedCroppedPixelToRawSensorPixel(
                pixelInRotatedPreCrop, preCropRegionRawX, preCropRegionRawY, preCropRegionSize, rotationCorrection);
        }

        /// <summary>
        /// Maps a pixel in RAW, PRE-ROTATION, FULL SENSOR space to its
        /// position in the ROTATED FULL FRAME -- the forward counterpart to
        /// CameraRayCalculator's inverse mapping, at FULL sensor scale (not
        /// just the pre-crop region). Mirrors RotateRgb24's per-pixel
        /// forward mapping exactly, applied analytically to one point.
        /// </summary>
        private Vector2Int MapRawFullSensorPixelToRotatedFullFrame(Vector2 rawPixel, int rawFullWidth, int rawFullHeight)
        {
            float xRaw = rawPixel.x;
            float yRaw = rawPixel.y;

            float dstX, dstY;

            switch (rotationCorrection)
            {
                case CameraImageCropper.RotationCorrection.Rotate90Clockwise:
                    dstX = rawFullHeight - 1f - yRaw;
                    dstY = xRaw;
                    break;

                case CameraImageCropper.RotationCorrection.Rotate90CounterClockwise:
                    dstX = yRaw;
                    dstY = rawFullWidth - 1f - xRaw;
                    break;

                case CameraImageCropper.RotationCorrection.Rotate180:
                    dstX = rawFullWidth - 1f - xRaw;
                    dstY = rawFullHeight - 1f - yRaw;
                    break;

                case CameraImageCropper.RotationCorrection.None:
                default:
                    dstX = xRaw;
                    dstY = yRaw;
                    break;
            }

            return new Vector2Int(Mathf.RoundToInt(dstX), Mathf.RoundToInt(dstY));
        }

        private void OnDestroy()
        {
            _isRunning = false;
            if (_loopRoutine != null)
            {
                StopCoroutine(_loopRoutine);
            }
            if (_yawSmoothingRoutine != null)
            {
                StopCoroutine(_yawSmoothingRoutine);
            }
            if (_gazeRoutine != null)
            {
                StopCoroutine(_gazeRoutine);
            }
            _stage1Worker?.Dispose();
            _stage2Worker?.Dispose();

            if (Instance == this)
            {
                Instance = null;
            }
        }
    }
}