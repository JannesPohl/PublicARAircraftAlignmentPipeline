using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>
    /// Tracks Stage 1 peak-count samples during the fast-polling confirmation
    /// window, deciding whether a SUSTAINED detection (real plane) is
    /// occurring vs. a brief false positive.
    ///
    /// Algorithm: samples fill a sliding window (confirmationWindowSeconds).
    /// CONFIRMED if >= requiredModeAgreementRatio of samples equal the mode
    /// exactly, and every other sample is within +/-1 of the mode. Re-checked
    /// after every sample once HasEnoughSamples. If the window fills without
    /// confirming, that's a valid "no plane" outcome, not an error.
    ///
    /// Only tracks/decides -- AlignmentPipeline owns timing/coroutines.
    /// </summary>
    public class DetectionConfirmationTracker
    {
        private readonly List<int> _peakCountSamples = new List<int>();
        private readonly int _maxSamples;
        private readonly float _requiredModeAgreementRatio;

        /// <summary>The configured required agreement ratio (e.g. 0.7 for 70%).</summary>
        public float RequiredModeAgreementRatio => _requiredModeAgreementRatio;

        /// <summary>Minimum samples before confirmation is attempted (roughly half the full window).</summary>
        private readonly int _minSamplesBeforeChecking;

        public DetectionConfirmationTracker(int maxSamples, float requiredModeAgreementRatio)
        {
            _maxSamples = maxSamples;
            _requiredModeAgreementRatio = requiredModeAgreementRatio;
            _minSamplesBeforeChecking = Mathf.Max(2, maxSamples / 2);
        }

        /// <summary>Clears all recorded samples -- called when starting/restarting a confirmation window.</summary>
        public void Reset()
        {
            _peakCountSamples.Clear();
        }

        /// <summary>Records one Stage 1 attempt's peak count into the rolling window, dropping the oldest sample if the window is already full.</summary>
        public void RecordSample(int peakCount)
        {
            _peakCountSamples.Add(peakCount);
            if (_peakCountSamples.Count > _maxSamples)
            {
                _peakCountSamples.RemoveAt(0);
            }
        }

        /// <summary>True once enough samples exist in the window for IsConfirmed/IsDefinitivelyNotConfirmed to be meaningful.</summary>
        public bool HasEnoughSamples => _peakCountSamples.Count >= _minSamplesBeforeChecking;

        /// <summary>True if the window is completely full (no more samples will be added without evicting an old one) -- used to detect the "window filled, never confirmed" no-plane outcome.</summary>
        public bool IsWindowFull => _peakCountSamples.Count >= _maxSamples;

        /// <summary>
        /// Fraction of samples in the current window that equal the mode
        /// exactly -- exposed standalone (not just used internally by
        /// IsConfirmed) so debug displays can show progress toward
        /// confirmation, not just the final yes/no outcome. Returns 0 if the
        /// window is empty.
        /// </summary>
        public float GetModeAgreementRatio()
        {
            if (_peakCountSamples.Count == 0)
                return 0f;

            int mode = GetMode();
            int modeCount = _peakCountSamples.Count(s => s == mode);
            return modeCount / (float)_peakCountSamples.Count;
        }

        /// <summary>
        /// True if the CURRENT window of samples satisfies the mode+tolerance
        /// confirmation condition (see class remarks). False if there aren't
        /// enough samples yet, OR there are enough samples but they don't
        /// (yet) satisfy the condition -- check HasEnoughSamples/IsWindowFull
        /// separately to distinguish "still gathering data" from "gathered
        /// enough data and it doesn't qualify".
        /// </summary>
        public bool IsConfirmed
        {
            get
            {
                if (!HasEnoughSamples)
                    return false;

                int mode = GetMode();
                float agreementRatio = GetModeAgreementRatio();

                if (agreementRatio < _requiredModeAgreementRatio)
                    return false;

                foreach (int sample in _peakCountSamples)
                {
                    if (System.Math.Abs(sample - mode) > 1)
                        return false;
                }

                return true;
            }
        }

        /// <summary>The most recently recorded peak count -- used by the caller to know how many peaks the CURRENT sample had, since matching should use the freshest data per project decision.</summary>
        public int LatestSampleCount => _peakCountSamples.Count > 0 ? _peakCountSamples[_peakCountSamples.Count - 1] : 0;

        /// <summary>
        /// The mode (most common peak count) among samples currently in the
        /// window, for diagnostics/debug display. Ties broken by preferring
        /// the LARGER count (arbitrary but deterministic -- a tie is already
        /// an ambiguous case, and it doesn't materially matter which is
        /// picked purely for display purposes).
        /// </summary>
        public int GetMode()
        {
            if (_peakCountSamples.Count == 0)
                return 0;

            return _peakCountSamples
                .GroupBy(s => s)
                .OrderByDescending(g => g.Count())
                .ThenByDescending(g => g.Key)
                .First()
                .Key;
        }

        /// <summary>Current window contents, for debug display.</summary>
        public IReadOnlyList<int> Samples => _peakCountSamples;
    }
}