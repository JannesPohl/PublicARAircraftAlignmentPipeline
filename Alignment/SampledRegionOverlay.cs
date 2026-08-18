using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace PlaneTracker
{
    /// <summary>
    /// Draws an on-screen overlay showing:
    ///   1. The screen region being sampled for Stage 1 this pass (reflects
    ///      the narrow-crop retry's region if one ran).
    ///   2. A circle at each detected aircraft's screen position.
    ///   3. Optionally, a live 30fps preview of what Stage 1 currently sees
    ///      (via CameraPreviewSampler), visible only above the horizon and
    ///      once a real Stage 1 pass has run. If gameObjectToDisableBelowHorizon
    ///      is assigned, it's SetActive(true/false) to match, and also
    ///      forced inactive whenever CV has genuinely locked a match, same
    ///      as the rest of this overlay.
    ///
    /// COORDINATE MAPPING: the crop rect is in ROTATED CAMERA IMAGE pixel
    /// space but must draw in screen pixel space. ARCameraBackground fills
    /// the screen via "cover" fit (uniform scale, cropping the excess
    /// dimension); MapImageRectToScreenRect replicates that exactly so the
    /// overlay lines up regardless of device aspect ratio/orientation.
    /// </summary>
    public class SampledRegionOverlay : MonoBehaviour
    {
        [Header("Sampled Region Box")]
        [SerializeField] private Color boxColor = Color.yellow;
        [SerializeField] private float boxLineThickness = 3f;

        [Header("Detection Circles")]
        [SerializeField] private Color circleColor = Color.red;
        [SerializeField] private float circleRadius = 12f;
        [SerializeField] private float circleLineThickness = 3f;
        [SerializeField] private int circleSegments = 24;

        [Header("Detection Heading Arrows")]
        [Tooltip("Arrow shows each detection's Stage 2 heading -- the current pass's raw reading during confirmation samples, switching to the final accumulated heading once a real match is attempted.")]
        [SerializeField] private Color arrowColor = Color.red;
        [Tooltip("Arrow shaft length in screen pixels.")]
        [SerializeField] private float arrowLength = 40f;
        [SerializeField] private float arrowLineThickness = 3f;
        [Tooltip("Length of each arrowhead line segment, in screen pixels.")]
        [SerializeField] private float arrowHeadLength = 10f;
        [Tooltip("Angle each arrowhead line splays back from the shaft direction, in degrees.")]
        [SerializeField] private float arrowHeadAngleDegrees = 25f;

        [Header("Stage 1 Invocation Flash")]
        [Tooltip("Border color briefly shown whenever Stage 1 is invoked.")]
        [SerializeField] private Color stage1FlashColor = Color.cyan;
        [Tooltip("Flash duration, in seconds.")]
        [SerializeField] private float stage1FlashDurationSeconds = 0.15f;

        [Header("Stage 1 Input Preview")]
        [Tooltip("Optional: displays the exact pre-normalization RGB crop fed into Stage 1 this pass, updated every invocation.")]
        [SerializeField] private RawImage stage1InputPreview;
        [Tooltip("Optional: a container/frame around stage1InputPreview, SetActive to match camera-above-horizon AND not CV-locked (same gating as the rest of this overlay).")]
        [SerializeField] private GameObject gameObjectToDisableBelowHorizon;

        private float _flashTimer;
        private bool _subscribedToStage1Event;
        private bool _subscribedToPreviewEvent;
        private bool _wasLockedByCvMatchLastFrame;

        private Texture2D _whitePixel;
        private Texture2D _stage1InputTexture;

        private void Awake()
        {
            _whitePixel = Texture2D.whiteTexture;
        }

        private void Update()
        {
            // deferred subscription -- Instance may not exist yet in Awake/Start
            if (!_subscribedToStage1Event && AlignmentPipeline.Instance != null)
            {
                AlignmentPipeline.Instance.OnStage1Invoked += HandleStage1Invoked;
                _subscribedToStage1Event = true;
            }

            if (!_subscribedToPreviewEvent && CameraPreviewSampler.Instance != null)
            {
                CameraPreviewSampler.Instance.OnPreviewFrameCaptured += HandlePreviewFrameCaptured;
                _subscribedToPreviewEvent = true;
            }

            // detect the TRANSITION into a CV lock, so we clear the preview once, not every frame while locked
            bool isLockedNow = AlignmentPipeline.Instance != null && AlignmentPipeline.Instance.IsLockedByCvMatch;
            if (isLockedNow && !_wasLockedByCvMatchLastFrame)
            {
                ClearStage1InputPreview();
            }
            _wasLockedByCvMatchLastFrame = isLockedNow;

            UpdateGameObjectToDisableBelowHorizon(isLockedNow);

            if (_flashTimer > 0f)
            {
                _flashTimer -= Time.deltaTime;
            }
        }

        /// <summary>Keeps gameObjectToDisableBelowHorizon active only when the camera is above the horizon AND CV hasn't locked a match.</summary>
        private void UpdateGameObjectToDisableBelowHorizon(bool isLockedByCvMatch)
        {
            if (gameObjectToDisableBelowHorizon == null || AlignmentPipeline.Instance == null)
                return;

            bool aboveHorizon = AlignmentPipeline.Instance.GetSignedCameraPitchDegrees() >= 0f;
            bool shouldBeActive = aboveHorizon && !isLockedByCvMatch;

            if (gameObjectToDisableBelowHorizon.activeSelf != shouldBeActive)
            {
                gameObjectToDisableBelowHorizon.SetActive(shouldBeActive);
            }
        }

        private void HandleStage1Invoked()
        {
            _flashTimer = stage1FlashDurationSeconds;
        }
        /// <summary>
        /// Clears the Stage 1 input preview texture to fully transparent
        /// the moment a CV lock engages - CameraPreviewSampler keeps
        /// firing OnPreviewFrameCaptured regardless of lock state, and
        /// HandlePreviewFrameCaptured now ignores those while locked, so
        /// without this the texture would sit frozen on stale content.
        /// </summary>
        private void ClearStage1InputPreview()
        {
            if (_stage1InputTexture == null)
                return; // nothing shown yet

            int pixelCount = _stage1InputTexture.width * _stage1InputTexture.height;
            var transparent = new byte[pixelCount * 4]; // all-zero = fully transparent black

            _stage1InputTexture.LoadRawTextureData(transparent);
            _stage1InputTexture.Apply();
        }

        /// <summary>
        /// Builds/updates a reused Texture2D from CameraPreviewSampler's
        /// RGBA32 frame data (RGBA32, not RGB24, since below-horizon frames
        /// use alpha=0 for transparency). Buffer is written top-down but
        /// LoadRawTextureData expects bottom-up, so rows are flipped first.
        /// </summary>
        private void HandlePreviewFrameCaptured(byte[] rgba32, int width, int height)
        {
            if (stage1InputPreview == null)
                return;

            // same gate as OnGUI -- CameraPreviewSampler keeps firing regardless of lock state, so skip explicitly
            if (AlignmentPipeline.Instance != null && AlignmentPipeline.Instance.IsLockedByCvMatch)
                return;

            if (_stage1InputTexture == null || _stage1InputTexture.width != width || _stage1InputTexture.height != height)
            {
                _stage1InputTexture = new Texture2D(width, height, TextureFormat.RGBA32, false);
                stage1InputPreview.texture = _stage1InputTexture;
            }

            _stage1InputTexture.LoadRawTextureData(FlipVertical(rgba32, width, height));
            _stage1InputTexture.Apply();
        }

        /// <summary>Row-flip for RGBA32 (4 bytes/pixel), same reasoning as TwoStagePipeline.FlipVertical.</summary>
        private static byte[] FlipVertical(byte[] rgba32, int width, int height)
        {
            var flipped = new byte[rgba32.Length];
            int rowBytes = width * 4;

            for (int y = 0; y < height; y++)
            {
                int srcRow = y;
                int dstRow = height - 1 - y;
                System.Array.Copy(rgba32, srcRow * rowBytes, flipped, dstRow * rowBytes, rowBytes);
            }

            return flipped;
        }

        private void OnDestroy()
        {
            if (AlignmentPipeline.Instance != null)
            {
                AlignmentPipeline.Instance.OnStage1Invoked -= HandleStage1Invoked;
            }

            if (CameraPreviewSampler.Instance != null)
            {
                CameraPreviewSampler.Instance.OnPreviewFrameCaptured -= HandlePreviewFrameCaptured;
            }

            if (_stage1InputTexture != null)
            {
                Destroy(_stage1InputTexture);
            }
        }

        private void OnGUI()
        {
            if (AlignmentPipeline.Instance == null)
                return;

            // once CV has genuinely locked a match, nothing from this overlay renders (box, circles,
            // arrows, preview) until AlignmentPipeline.ResetAlignmentTracking(). A gaze-only lock is NOT gated by this.
            if (AlignmentPipeline.Instance.IsLockedByCvMatch)
                return;

            AlignmentDebugState state = AlignmentPipeline.Instance.LastPassDebugState;
            if (state == null || !state.PipelineRanThisPass)
                return;

            if (state.RotatedFullFrameDimensions.x <= 0 || state.RotatedFullFrameDimensions.y <= 0)
                return; // no valid pass data yet

            Rect screenBoxRect = MapImageRectToScreenRect(
                state.Stage1SampledRegionInFullFramePixels, state.RotatedFullFrameDimensions);

            Color currentBoxColor = _flashTimer > 0f ? stage1FlashColor : boxColor;
            DrawRectOutline(screenBoxRect, currentBoxColor, boxLineThickness);

            foreach (DetectionOverlayInfo info in state.DetectionOverlayInfos)
            {
                Vector2 screenPoint = MapImagePointToScreenPoint(info.PixelPosition, state.RotatedFullFrameDimensions);
                DrawCircleOutline(screenPoint, circleRadius, circleColor, circleLineThickness, circleSegments);

                // heading arrow: start = Stage 1 peak, direction = Stage 2 output, drawn via this class's own OnGUI DrawLine
                //
                // NO Y-FLIP: info.Heading is image-space (+y down), same convention OnGUI screen space
                // already uses -- the flip elsewhere (SkyMath.ApparentHeadingSimilarity) is specific to
                // comparing against ApparentHeading2D's different (+y up) output, not a general rule.
                if (info.Heading.sqrMagnitude > 1e-8f)
                {
                    Vector2 arrowDirection = info.Heading.normalized;
                    Vector2 arrowEnd = screenPoint + arrowDirection * arrowLength;
                    DrawArrow(screenPoint, arrowEnd, arrowColor, arrowLineThickness);
                }
            }
        }

        /// <summary>Draws an arrow (shaft + two angled head lines) via the DrawLine primitive.</summary>
        private void DrawArrow(Vector2 start, Vector2 end, Color color, float thickness)
        {
            DrawLine(start, end, color, thickness);

            Vector2 direction = (end - start);
            if (direction.sqrMagnitude < 1e-8f)
                return; // zero-length arrow

            direction.Normalize();

            // two head lines angled back from the tip at +/- arrowHeadAngleDegrees
            float headAngleRad = arrowHeadAngleDegrees * Mathf.Deg2Rad;
            Vector2 headLeft = RotateVector(-direction, headAngleRad) * arrowHeadLength;
            Vector2 headRight = RotateVector(-direction, -headAngleRad) * arrowHeadLength;

            DrawLine(end, end + headLeft, color, thickness);
            DrawLine(end, end + headRight, color, thickness);
        }

        private static Vector2 RotateVector(Vector2 v, float radians)
        {
            float cos = Mathf.Cos(radians);
            float sin = Mathf.Sin(radians);
            return new Vector2(v.x * cos - v.y * sin, v.x * sin + v.y * cos);
        }

        /// <summary>Maps a point in rotated camera image space to screen space, replicating ARCameraBackground's "cover" fit (uniform scale, centered, cropping the excess axis). Works regardless of which axis gets cropped.</summary>
        private static Vector2 MapImagePointToScreenPoint(Vector2 imagePoint, Vector2Int imageDimensions)
        {
            float screenWidth = Screen.width;
            float screenHeight = Screen.height;

            // "cover" fit: the larger per-axis scale factor is used for both axes,
            // so the scaled image fully covers the screen on both dimensions
            float scaleX = screenWidth / imageDimensions.x;
            float scaleY = screenHeight / imageDimensions.y;
            float coverScale = Mathf.Max(scaleX, scaleY);

            float scaledImageWidth = imageDimensions.x * coverScale;
            float scaledImageHeight = imageDimensions.y * coverScale;

            // centering offset: how far the scaled image extends past the screen on each axis (the cropped amount)
            float offsetX = (scaledImageWidth - screenWidth) / 2f;
            float offsetY = (scaledImageHeight - screenHeight) / 2f;

            float screenX = imagePoint.x * coverScale - offsetX;
            float screenY = imagePoint.y * coverScale - offsetY;

            return new Vector2(screenX, screenY);
        }

        private static Rect MapImageRectToScreenRect(RectInt imageRect, Vector2Int imageDimensions)
        {
            Vector2 topLeft = MapImagePointToScreenPoint(
                new Vector2(imageRect.xMin, imageRect.yMin), imageDimensions);
            Vector2 bottomRight = MapImagePointToScreenPoint(
                new Vector2(imageRect.xMax, imageRect.yMax), imageDimensions);

            return Rect.MinMaxRect(topLeft.x, topLeft.y, bottomRight.x, bottomRight.y);
        }

        private void DrawRectOutline(Rect rect, Color color, float thickness)
        {
            DrawLine(new Vector2(rect.xMin, rect.yMin), new Vector2(rect.xMax, rect.yMin), color, thickness);
            DrawLine(new Vector2(rect.xMax, rect.yMin), new Vector2(rect.xMax, rect.yMax), color, thickness);
            DrawLine(new Vector2(rect.xMax, rect.yMax), new Vector2(rect.xMin, rect.yMax), color, thickness);
            DrawLine(new Vector2(rect.xMin, rect.yMax), new Vector2(rect.xMin, rect.yMin), color, thickness);
        }

        private void DrawCircleOutline(Vector2 center, float radius, Color color, float thickness, int segments)
        {
            Vector2 previous = center + new Vector2(radius, 0f);

            for (int i = 1; i <= segments; i++)
            {
                float angle = (i / (float)segments) * Mathf.PI * 2f;
                Vector2 current = center + new Vector2(Mathf.Cos(angle) * radius, Mathf.Sin(angle) * radius);
                DrawLine(previous, current, color, thickness);
                previous = current;
            }
        }

        /// <summary>Draws a line via GUI.DrawTexture with a rotated matrix -- OnGUI has no native line primitive.</summary>
        private void DrawLine(Vector2 pointA, Vector2 pointB, Color color, float thickness)
        {
            Vector2 delta = pointB - pointA;
            float length = delta.magnitude;
            if (length < 0.001f)
                return;

            float angle = Mathf.Atan2(delta.y, delta.x) * Mathf.Rad2Deg;

            Color previousColor = GUI.color;
            Matrix4x4 previousMatrix = GUI.matrix;

            GUI.color = color;
            GUIUtility.RotateAroundPivot(angle, pointA);
            GUI.DrawTexture(new Rect(pointA.x, pointA.y - thickness / 2f, length, thickness), _whitePixel);

            GUI.matrix = previousMatrix;
            GUI.color = previousColor;
        }
    }
}