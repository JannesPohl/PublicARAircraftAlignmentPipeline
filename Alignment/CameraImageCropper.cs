using Unity.Collections;
using Unity.InferenceEngine;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

/// <summary>Handles XRCpuImage acquisition and crop/downsample/normalize into tensors. Coordinate math is exposed so peaks found in a downsampled crop can be mapped back to full-resolution image coordinates.</summary>
public class CameraImageCropper
{
    private static readonly float[] ImageNetMean = { 0.485f, 0.456f, 0.406f };
    private static readonly float[] ImageNetStd = { 0.229f, 0.224f, 0.225f };

    public enum RotationCorrection
    {
        None,
        Rotate90Clockwise,
        Rotate90CounterClockwise,
        Rotate180
    }

    /// <summary>Where a crop was taken from in the original camera image, needed to map model-space coords back to original pixels.</summary>
    public struct CropInfo
    {
        public int OriginalImageWidth;
        public int OriginalImageHeight;
        public int CropX;          // top-left of the crop, in original image pixels
        public int CropY;
        public int CropSize;       // crop is always square (e.g. 256)
        public int ModelInputSize; // downsampled size fed to the model (e.g. 128)
    }

    /// <summary>
    /// The two numbers that vary per-pass in AlignmentPipeline's acquire-
    /// region-rotate-crop chain (position is always centered, so it's
    /// re-derivable, never stored). Published every real Stage 1 pass so
    /// CameraPreviewSampler can replay the exact chain for its 30fps
    /// preview without independently re-deriving crop geometry.
    /// </summary>
    public struct Stage1CropConfig
    {
        /// <summary>Matches AlignmentPipeline's sourceRegionSize for the publishing pass.</summary>
        public int SourceRegionSize;

        /// <summary>Matches AlignmentPipeline's stage1CropSize (wide or narrow) for the publishing pass.</summary>
        public int Stage1CropSize;

        /// <summary>Matches AlignmentPipeline's modelInputSize.</summary>
        public int ModelInputSize;

        /// <summary>True once a real config has been published -- distinct from a genuinely zero-sized config.</summary>
        public bool IsValid;
    }

    /// <summary>The most recently published Stage1CropConfig, set by AlignmentPipeline and read by CameraPreviewSampler.</summary>
    public static Stage1CropConfig CurrentStage1CropConfig { get; set; }

    /// <summary>Tries to acquire the latest CPU camera image from AR Foundation. Caller MUST call cpuImage.Dispose() when done.</summary>
    public static bool TryAcquireLatestCpuImage(ARCameraManager cameraManager, out XRCpuImage cpuImage)
    {
        return cameraManager.TryAcquireLatestCpuImage(out cpuImage);
    }

    /// <summary>
    /// Replays AlignmentPipeline's exact acquire-region-rotate-crop-downsample
    /// chain using the most recently published Stage1CropConfig, against a
    /// fresh CPU image acquired now -- for CameraPreviewSampler's 30fps
    /// preview. Returns false if no config has been published yet, or if
    /// acquisition/conversion fails.
    ///
    /// Does NOT run Stage 1 or touch AlignmentPipeline's state - a pure,
    /// stateless replay. Callers must avoid calling this the same frame
    /// AlignmentPipeline is acquiring a CPU image for a real pass (see
    /// IsAcquiringCpuImageThisFrame).
    /// </summary>
    public static bool TryReplayStage1CropChain(
        ARCameraManager cameraManager, RotationCorrection rotationCorrection,
        out NativeArray<byte> stage1Rgb, out int width, out int height)
    {
        stage1Rgb = default;
        width = 0;
        height = 0;

        Stage1CropConfig config = CurrentStage1CropConfig;
        if (!config.IsValid)
            return false;

        if (!TryAcquireLatestCpuImage(cameraManager, out XRCpuImage cpuImage))
            return false;

        using (cpuImage)
        {
            int sourceRegionSize = Mathf.Min(config.SourceRegionSize, Mathf.Min(cpuImage.width, cpuImage.height));
            int sourceRegionX = (cpuImage.width - sourceRegionSize) / 2;
            int sourceRegionY = (cpuImage.height - sourceRegionSize) / 2;

            var regionConversionParams = new XRCpuImage.ConversionParams
            {
                inputRect = new RectInt(sourceRegionX, sourceRegionY, sourceRegionSize, sourceRegionSize),
                outputDimensions = new Vector2Int(sourceRegionSize, sourceRegionSize),
                outputFormat = TextureFormat.RGB24,
                transformation = XRCpuImage.Transformation.None
            };

            int regionSize = cpuImage.GetConvertedDataSize(regionConversionParams);
            var regionRgb = new NativeArray<byte>(regionSize, Allocator.Persistent);
            cpuImage.Convert(regionConversionParams, regionRgb);

            NativeArray<byte> rotatedRgb = RotateRgb24(
                regionRgb, sourceRegionSize, sourceRegionSize, rotationCorrection,
                out int imgW, out int imgH);
            regionRgb.Dispose();

            ComputeCenteredCropRect(imgW, imgH, imgW / 2, imgH / 2, config.Stage1CropSize,
                out int stage1CropX, out int stage1CropY);

            stage1Rgb = CropAndDownsampleRgb24(
                rotatedRgb, imgW, imgH, stage1CropX, stage1CropY, config.Stage1CropSize, config.ModelInputSize,
                out _);
            rotatedRgb.Dispose();

            width = config.ModelInputSize;
            height = config.ModelInputSize;
            return true;
        }
    }

    /// <summary>Computes a centered square crop rect (clamped to image bounds) for the given size, centered at (centerX, centerY).</summary>
    public static void ComputeCenteredCropRect(
        int imageWidth, int imageHeight,
        int centerX, int centerY, int cropSize,
        out int cropX, out int cropY)
    {
        cropX = Mathf.Clamp(centerX - cropSize / 2, 0, Mathf.Max(0, imageWidth - cropSize));
        cropY = Mathf.Clamp(centerY - cropSize / 2, 0, Mathf.Max(0, imageHeight - cropSize));
    }

    /// <summary>
    /// Rotates a full-resolution RGB24 buffer, returning a new buffer and
    /// the resulting (possibly swapped) width/height. Needed because
    /// Android camera sensors are natively landscape and XRCpuImage.Convert
    /// doesn't auto-correct for portrait orientation.
    /// WARNING: operates on the FULL frame -- expensive per-frame at large resolutions.
    /// </summary>
    public static NativeArray<byte> RotateRgb24(
        NativeArray<byte> source, int width, int height,
        RotationCorrection rotation, out int outWidth, out int outHeight)
    {
        if (rotation == RotationCorrection.None)
        {
            outWidth = width;
            outHeight = height;
            var copy = new NativeArray<byte>(source.Length, Allocator.Persistent);
            source.CopyTo(copy);
            return copy;
        }

        bool swapDims = rotation == RotationCorrection.Rotate90Clockwise ||
                         rotation == RotationCorrection.Rotate90CounterClockwise;

        outWidth = swapDims ? height : width;
        outHeight = swapDims ? width : height;

        var rotated = new NativeArray<byte>(source.Length, Allocator.Persistent);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int srcIdx = (y * width + x) * 3;

                int dstX, dstY;
                switch (rotation)
                {
                    case RotationCorrection.Rotate90Clockwise:
                        dstX = height - 1 - y;
                        dstY = x;
                        break;
                    case RotationCorrection.Rotate90CounterClockwise:
                        dstX = y;
                        dstY = width - 1 - x;
                        break;
                    case RotationCorrection.Rotate180:
                        dstX = width - 1 - x;
                        dstY = height - 1 - y;
                        break;
                    default:
                        dstX = x;
                        dstY = y;
                        break;
                }

                int dstIdx = (dstY * outWidth + dstX) * 3;
                rotated[dstIdx + 0] = source[srcIdx + 0];
                rotated[dstIdx + 1] = source[srcIdx + 1];
                rotated[dstIdx + 2] = source[srcIdx + 2];
            }
        }

        return rotated;
    }

    /// <summary>Crops and nearest-neighbor downsamples a region from an already-converted RGB24 buffer (e.g. after rotation, where XRCpuImage.Convert can't be used directly).</summary>
    public static NativeArray<byte> CropAndDownsampleRgb24(
        NativeArray<byte> source, int sourceWidth, int sourceHeight,
        int cropX, int cropY, int cropSize, int outputSize,
        out CropInfo cropInfo)
    {
        cropInfo = new CropInfo
        {
            OriginalImageWidth = sourceWidth,
            OriginalImageHeight = sourceHeight,
            CropX = cropX,
            CropY = cropY,
            CropSize = cropSize,
            ModelInputSize = outputSize
        };

        var output = new NativeArray<byte>(outputSize * outputSize * 3, Allocator.Persistent);
        float step = (float)cropSize / outputSize;

        for (int oy = 0; oy < outputSize; oy++)
        {
            int srcY = cropY + Mathf.Clamp((int)(oy * step), 0, cropSize - 1);
            srcY = Mathf.Clamp(srcY, 0, sourceHeight - 1);

            for (int ox = 0; ox < outputSize; ox++)
            {
                int srcX = cropX + Mathf.Clamp((int)(ox * step), 0, cropSize - 1);
                srcX = Mathf.Clamp(srcX, 0, sourceWidth - 1);

                int srcIdx = (srcY * sourceWidth + srcX) * 3;
                int dstIdx = (oy * outputSize + ox) * 3;

                output[dstIdx + 0] = source[srcIdx + 0];
                output[dstIdx + 1] = source[srcIdx + 1];
                output[dstIdx + 2] = source[srcIdx + 2];
            }
        }

        return output;
    }

    /// <summary>Converts RGB24 bytes into a normalized NCHW float tensor (ImageNet mean/std), ready for inference. Caller owns disposal.</summary>
    public static Tensor<float> ToNormalizedTensor(NativeArray<byte> rgb24, int width, int height)
    {
        var tensor = new Tensor<float>(new TensorShape(1, 3, height, width));

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int srcIdx = (y * width + x) * 3;
                float r = rgb24[srcIdx + 0] / 255f;
                float g = rgb24[srcIdx + 1] / 255f;
                float b = rgb24[srcIdx + 2] / 255f;

                r = (r - ImageNetMean[0]) / ImageNetStd[0];
                g = (g - ImageNetMean[1]) / ImageNetStd[1];
                b = (b - ImageNetMean[2]) / ImageNetStd[2];

                tensor[0, 0, y, x] = r;
                tensor[0, 1, y, x] = g;
                tensor[0, 2, y, x] = b;
            }
        }

        return tensor;
    }

    /// <summary>Maps a model-input-space coordinate for a given crop back to pixel coordinates in the original camera image.</summary>
    public static Vector2Int MapModelCoordToOriginalImage(Vector2 modelSpaceCoord, CropInfo cropInfo)
    {
        float scale = (float)cropInfo.CropSize / cropInfo.ModelInputSize;
        float origX = cropInfo.CropX + modelSpaceCoord.x * scale;
        float origY = cropInfo.CropY + modelSpaceCoord.y * scale;
        return new Vector2Int(Mathf.RoundToInt(origX), Mathf.RoundToInt(origY));
    }
}