using System;
using Unity.Collections;
using UnityEngine;
using UnityEngine.XR.ARFoundation;

namespace PlaneTracker
{
    /// <summary>
    /// Samples the camera at 30fps to preview "what Stage 1 would currently
    /// see", replaying AlignmentPipeline's most recently published crop
    /// config against a fresh CPU image each time -- without invoking
    /// Stage 1 or touching AlignmentPipeline's state. Fires
    /// OnPreviewFrameCaptured with RGBA32 pixel data each frame.
    ///
    /// - Visible only while the camera is above the horizon; below it, emits
    ///   a fully transparent frame instead.
    /// - Waits for AlignmentPipeline to publish a valid crop config before showing anything.
    /// - Replays the same config until AlignmentPipeline publishes a new one.
    ///
    /// COORDINATION: checks AlignmentPipeline.IsAcquiringCpuImageThisFrame in
    /// LateUpdate, not Update - AlignmentPipeline's WaitForSeconds coroutine
    /// resumes after Update() but before LateUpdate(), so only LateUpdate
    /// sees the flag correctly set for the current frame; Update would see
    /// stale state from the previous frame.
    /// </summary>
    public class CameraPreviewSampler : MonoBehaviour
    {
        public static CameraPreviewSampler Instance { get; private set; }

        [SerializeField] private ARCameraManager cameraManager;

        [Tooltip("Target preview frame rate.")]
        [SerializeField] private float targetFrameRate = 30f;

        /// <summary>Fired with RGBA32 pixel data (top-down row order) each new preview frame, visible or transparent.</summary>
        public event Action<byte[], int, int> OnPreviewFrameCaptured;

        private float _accumulatedTime;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
        }

        private void LateUpdate()
        {
            bool skipThisFrame = AlignmentPipeline.Instance != null && AlignmentPipeline.Instance.IsAcquiringCpuImageThisFrame;

            if (skipThisFrame)
                return;

            _accumulatedTime += Time.deltaTime;
            float targetInterval = targetFrameRate > 0f ? 1f / targetFrameRate : 0f;

            if (_accumulatedTime < targetInterval)
                return;

            _accumulatedTime = 0f;

            SampleOneFrame();
        }

        private void SampleOneFrame()
        {
            if (cameraManager == null || AlignmentPipeline.Instance == null || OnPreviewFrameCaptured == null)
                return;

            if (!CameraImageCropper.CurrentStage1CropConfig.IsValid)
                return;

            float pitchDegrees = AlignmentPipeline.Instance.GetSignedCameraPitchDegrees();
            bool aboveHorizon = pitchDegrees >= 0f;

            if (!aboveHorizon)
            {
                EmitTransparentFrame();
                return;
            }

            bool replayed = CameraImageCropper.TryReplayStage1CropChain(
                cameraManager, AlignmentPipeline.Instance.RotationCorrection,
                out NativeArray<byte> stage1Rgb, out int width, out int height);

            if (!replayed)
            {
                // acquisition failed this tick (e.g. no frame yet) - not an error, just skip
                return;
            }

            using (stage1Rgb)
            {
                byte[] rgba = ConvertRgb24ToRgba32(stage1Rgb, opaque: true);
                OnPreviewFrameCaptured.Invoke(rgba, width, height);
            }
        }

        /// <summary>Emits a transparent frame at the last-known preview resolution.</summary>
        private void EmitTransparentFrame()
        {
            int size = CameraImageCropper.CurrentStage1CropConfig.ModelInputSize;
            if (size <= 0)
                return;

            var rgba = new byte[size * size * 4];
            OnPreviewFrameCaptured.Invoke(rgba, size, size);
        }

        /// <summary>Converts a top-down RGB24 buffer to RGBA32, with additional opaque parameter.</summary>
        private static byte[] ConvertRgb24ToRgba32(NativeArray<byte> rgb24, bool opaque)
        {
            int pixelCount = rgb24.Length / 3;
            var rgba = new byte[pixelCount * 4];
            byte alpha = opaque ? (byte)255 : (byte)0;

            for (int i = 0; i < pixelCount; i++)
            {
                rgba[i * 4 + 0] = rgb24[i * 3 + 0];
                rgba[i * 4 + 1] = rgb24[i * 3 + 1];
                rgba[i * 4 + 2] = rgb24[i * 3 + 2];
                rgba[i * 4 + 3] = alpha;
            }

            return rgba;
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }
    }
}