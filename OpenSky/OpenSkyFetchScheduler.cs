using System.Collections;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>
    /// Owns OpenSky fetch scheduling only (see LocalSpaceUpdater for origin
    /// tracking/conversion). Waits for a location fix, fires 3 initial
    /// fetches 5s apart (to quickly build PositionHistory for real-reading-
    /// derived heading), then settles into a steady interval. Each fetch
    /// uses the user's current location and a fixed bounding box.
    /// </summary>
    public class OpenSkyFetchScheduler : MonoBehaviour
    {
        [Header("Bounding Box")]
        [SerializeField] private float boundingBoxSizeMeters = 100_000f;

        [Header("Initial Burst")]
        [Tooltip("Number of initial fetches fired in quick succession once a fix is available.")]
        [SerializeField] private int initialFetchCount = 3;

        [Tooltip("Delay between each initial fetch, in seconds.")]
        [SerializeField] private float initialFetchDelaySeconds = 5f;

        [Header("Steady State")]
        [Tooltip("Fetch interval after the initial burst.")]
        [SerializeField] private float steadyFetchIntervalSeconds = 20f;

        [Header("Request Options")]
        [SerializeField] private bool includeCategory = true;

        [Tooltip("How often to check for a location fix before the first fetch, in seconds.")]
        [SerializeField] private float locationPollIntervalSeconds = 1f;

        private Coroutine _schedulingRoutine;

        private void Start()
        {
            _schedulingRoutine = StartCoroutine(SchedulingRoutine());
        }

        private IEnumerator SchedulingRoutine()
        {
            yield return WaitForLocationFix();

            for (int i = 0; i < initialFetchCount; i++)
            {
                TriggerFetch();

                // don't wait after the final initial fetch
                if (i < initialFetchCount - 1)
                {
                    yield return new WaitForSeconds(initialFetchDelaySeconds);
                }
            }

            while (true)
            {
                yield return new WaitForSeconds(steadyFetchIntervalSeconds);
                TriggerFetch();
            }
        }

        private IEnumerator WaitForLocationFix()
        {
            while (LocationManager.Instance == null || !LocationManager.Instance.HasFix)
            {
                yield return new WaitForSeconds(locationPollIntervalSeconds);
            }
        }

        private void TriggerFetch()
        {
            if (LocationManager.Instance == null || !LocationManager.Instance.HasFix)
            {
                Debug.LogWarning("[OpenSkyFetchScheduler] Location fix lost; skipping this scheduled fetch.");
                return;
            }

            if (PlaneManager.Instance == null)
            {
                Debug.LogWarning("[OpenSkyFetchScheduler] PlaneManager not ready yet; skipping this scheduled fetch.");
                return;
            }

            PlaneManager.Instance.FetchStateVectors(
                LocationManager.Instance.Latitude,
                LocationManager.Instance.Longitude,
                boundingBoxSizeMeters,
                boundingBoxSizeMeters,
                includeCategory: includeCategory);
        }

        private void OnDestroy()
        {
            if (_schedulingRoutine != null)
            {
                StopCoroutine(_schedulingRoutine);
            }
        }
    }
}