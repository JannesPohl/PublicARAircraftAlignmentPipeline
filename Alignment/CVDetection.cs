using UnityEngine;

namespace PlaneTracker
{
    /// <summary>One CV detection (Stage 1 peak + Stage 2 heading/confidence), in the form needed to match against OpenSky planes.</summary>
    public readonly struct CvDetection
    {
        /// <summary>World-space direction to the detected aircraft, in the AR session's CURRENT (possibly yaw-misaligned) frame.</summary>
        public readonly Vector3 WorldDirection;

        /// <summary>Stage 2's raw (dx, dy) output, image-space (+x right, +y down).</summary>
        public readonly Vector2 Stage2DxDy;

        /// <summary>Stage 2's confidence score, [0,1].</summary>
        public readonly float Confidence;

        /// <summary>Stage 1's heatmap peak value, for diagnostics.</summary>
        public readonly float Stage1PeakValue;

        public CvDetection(Vector3 worldDirection, Vector2 stage2DxDy, float confidence, float stage1PeakValue)
        {
            WorldDirection = worldDirection;
            Stage2DxDy = stage2DxDy;
            Confidence = confidence;
            Stage1PeakValue = stage1PeakValue;
        }
    }
}