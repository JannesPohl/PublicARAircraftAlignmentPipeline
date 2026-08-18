using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

namespace PlaneTracker
{
    /// <summary>
    /// Converts a pixel in the ROTATED, PRE-CROPPED camera image into a
    /// world-space direction, using AR Foundation's device-accurate
    /// intrinsics.
    /// Transform each pixel backward
    /// through the pipeline's rotation + offset into raw sensor space, then
    /// apply the raw intrinsics directly -- reuses the same inverse-rotation
    /// logic already exercised elsewhere (RotateRgb24's forward mapping).
    /// </summary>
    public static class CameraRayCalculator
    {
        /// <summary>Computes a normalized world-space direction for a pixel in the ROTATED, PRE-CROPPED image space (cropInfo's coordinate space).</summary>
        /// <param name="pixelInRotatedCroppedImage">Pixel relative to the top-left of the ROTATED pre-crop region (not the full sensor).</param>
        /// <param name="preCropRegionRawX">Pre-crop region's X offset in the RAW (pre-rotation) sensor image, in pixels (e.g. AlignmentPipeline's sourceRegionX).</param>
        /// <param name="preCropRegionRawY">Pre-crop region's Y offset in the RAW (pre-rotation) sensor image, in pixels (e.g. AlignmentPipeline's sourceRegionY).</param>
        /// <param name="preCropRegionSize">Pre-crop region's size (square) in RAW (pre-rotation) sensor pixels.</param>
        /// <param name="cameraManager">The ARCameraManager to query intrinsics from.</param>
        /// <param name="rotation">The SAME rotation correction applied earlier in the pipeline -- must match.</param>
        /// <param name="cameraTransform">World transform for the camera-local ray, kept in sync with device pose by AR Foundation.</param>
        /// <param name="worldDirection">Resulting normalized world-space direction, if successful.</param>
        /// <returns>False if intrinsics couldn't be obtained (worldDirection is Vector3.zero).</returns>
        public static bool TryComputeWorldRay(
            Vector2 pixelInRotatedCroppedImage,
            int preCropRegionRawX,
            int preCropRegionRawY,
            int preCropRegionSize,
            ARCameraManager cameraManager,
            CameraImageCropper.RotationCorrection rotation,
            Transform cameraTransform,
            out Vector3 worldDirection)
        {
            worldDirection = Vector3.zero;

            if (cameraManager == null || cameraTransform == null)
                return false;

            if (!cameraManager.TryGetIntrinsics(out XRCameraIntrinsics rawIntrinsics))
                return false;

            Vector2 rawSensorPixel = MapRotatedCroppedPixelToRawSensorPixel(
                pixelInRotatedCroppedImage, preCropRegionRawX, preCropRegionRawY, preCropRegionSize, rotation);

            // standard pinhole unprojection using the raw intrinsics (pixel already in raw sensor space)
            // Y flipped: image row 0 is top, camera-local +Y is up
            float x = (rawSensorPixel.x - rawIntrinsics.principalPoint.x) / rawIntrinsics.focalLength.x;
            float y = -(rawSensorPixel.y - rawIntrinsics.principalPoint.y) / rawIntrinsics.focalLength.y;
            float z = 1f;

            Vector3 cameraLocalRay = new Vector3(x, y, z).normalized;
            worldDirection = cameraTransform.TransformDirection(cameraLocalRay);

            return true;
        }

        /// <summary>
        /// Maps a pixel in the ROTATED, PRE-CROPPED image back to the RAW,
        /// PRE-ROTATION, FULL SENSOR image -- the inverse of AlignmentPipeline's
        /// crop-then-rotate transform. Public so other pipeline code (e.g.
        /// SampledRegionOverlay) reuses this instead of re-deriving it.
        /// Step 1: inverse rotation, recovering position in the unrotated pre-crop region.
        /// Step 2: add the pre-crop region's raw-sensor offset.
        /// </summary>
        public static Vector2 MapRotatedCroppedPixelToRawSensorPixel(
            Vector2 pixelInRotated, int preCropRegionRawX, int preCropRegionRawY, int preCropRegionSize,
            CameraImageCropper.RotationCorrection rotation)
        {
            float xRot = pixelInRotated.x;
            float yRot = pixelInRotated.y;
            float regionSize = preCropRegionSize; // pre-crop region is always square (see AlignmentPipeline)

            float xRegion, yRegion; // position within the UNROTATED pre-crop region

            switch (rotation)
            {
                case CameraImageCropper.RotationCorrection.Rotate90Clockwise:
                    // Forward (RotateRgb24): dstX = height-1-y, dstY = x (for a square region, height == regionSize)
                    // Inverse: y = regionSize-1-dstX, x = dstY
                    xRegion = yRot;
                    yRegion = regionSize - 1f - xRot;
                    break;

                case CameraImageCropper.RotationCorrection.Rotate90CounterClockwise:
                    // Forward: dstX = y, dstY = width-1-x (width == regionSize)
                    // Inverse: y = dstX, x = regionSize-1-dstY
                    xRegion = regionSize - 1f - yRot;
                    yRegion = xRot;
                    break;

                case CameraImageCropper.RotationCorrection.Rotate180:
                    // Forward: dstX = width-1-x, dstY = height-1-y
                    // Inverse is identical (180 deg is self-inverse)
                    xRegion = regionSize - 1f - xRot;
                    yRegion = regionSize - 1f - yRot;
                    break;

                case CameraImageCropper.RotationCorrection.None:
                default:
                    xRegion = xRot;
                    yRegion = yRot;
                    break;
            }

            return new Vector2(xRegion + preCropRegionRawX, yRegion + preCropRegionRawY);
        }
    }
}