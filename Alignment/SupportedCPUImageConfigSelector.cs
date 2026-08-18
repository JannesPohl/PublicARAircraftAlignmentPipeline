using System.Collections;
using Unity.Collections;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

namespace PlaneTracker
{
    /// <summary>
    /// Selects the highest-resolution CPU image config for an ARCameraManager.
    /// AR Foundation can default to a low resolution rather than the
    /// device's best-available. Runs continuously for resolutionSelectionWindowSeconds
    /// after Start() in case config list is empty/changing during AR
    /// session startup, then stops (assumes stable).
    /// </summary>
    public class SupportedCpuImageConfigSelector : MonoBehaviour
    {
        [SerializeField] private ARCameraManager cameraManager;

        [Tooltip("How long after Start() to keep re-selecting the highest-resolution config, in seconds.")]
        [SerializeField] private float resolutionSelectionWindowSeconds = 10f;
        [Tooltip("How often to re-check the camera configuration during the selection window, in seconds.")]
        [SerializeField] private float resolutionCheckInterval = 0.5f;

        /// <summary>Highest resolution found among supported configs, as of the last check. Zero until first check.</summary>
        public Vector2Int HighestAvailableResolution { get; private set; }

        /// <summary>Resolution actually selected/active, as of the last check. Zero until first check.</summary>
        public Vector2Int SelectedResolution { get; private set; }

        private void Start()
        {
            StartCoroutine(SelectHighestResolutionForWindow());
        }

        /// <summary>Re-checks and selects the highest-resolution config for resolutionSelectionWindowSeconds, then stops.</summary>
        private IEnumerator SelectHighestResolutionForWindow()
        {
            float elapsed = 0f;

            while (elapsed < resolutionSelectionWindowSeconds)
            {
                TrySelectHighestResolutionConfiguration();
                yield return new WaitForSeconds(resolutionCheckInterval);
                elapsed += resolutionCheckInterval;
            }
        }

        /// <summary>Switches to the highest-resolution supported config if a better one is available. No-op if already optimal. Safe to call anytime.</summary>
        public void TrySelectHighestResolutionConfiguration()
        {
            if (cameraManager == null || cameraManager.subsystem == null || !cameraManager.subsystem.running)
            {
                return;
            }

            using (NativeArray<XRCameraConfiguration> configs = cameraManager.GetConfigurations(Allocator.Temp))
            {
                if (!configs.IsCreated || configs.Length == 0)
                {
                    return;
                }

                XRCameraConfiguration best = configs[0];
                for (int i = 1; i < configs.Length; i++)
                {
                    if (configs[i].resolution.x * configs[i].resolution.y > best.resolution.x * best.resolution.y)
                    {
                        best = configs[i];
                    }
                }

                HighestAvailableResolution = best.resolution;

                var current = cameraManager.currentConfiguration;
                bool alreadyOptimal = current.HasValue &&
                                       current.Value.resolution.x == best.resolution.x &&
                                       current.Value.resolution.y == best.resolution.y;

                if (!alreadyOptimal)
                {
                    cameraManager.currentConfiguration = best;
                }

                SelectedResolution = best.resolution;
            }
        }
    }
}