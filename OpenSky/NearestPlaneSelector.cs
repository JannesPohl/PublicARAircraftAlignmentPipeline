using UnityEngine.UI;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>
    /// Finds the plane the camera is most closely AIMED at (smallest angle
    /// to camera.forward), NOT the physically closest by 3D distance.
    /// SelectNearestPlane() commits it as PlaneManager.SelectedPlane,
    /// which auto-triggers AeroDataBoxScheduler's selection-change query.
    /// </summary>
    public class NearestPlaneSelector : MonoBehaviour
    {
        [Header("Nearest Plane Selector Button")]
        [SerializeField] private Button selectNearestPlaneButton;
        public static NearestPlaneSelector Instance { get; private set; }

        private Camera _camera;

        /// <summary>Nearest-by-angle candidate plane this frame, or null if none.</summary>
        public Plane NearestPlane { get; private set; }

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;

            _camera = Camera.main;
        }

        private void OnEnable()
        {
            selectNearestPlaneButton.onClick.AddListener(SelectNearestPlane);
        }

        private void OnDisable()
        {
            selectNearestPlaneButton.onClick.RemoveListener(SelectNearestPlane);
        }

        private void Update()
        {
            if (_camera == null)
            {
                _camera = Camera.main;
                if (_camera == null)
                    return;
            }

            NearestPlane = ComputeNearestPlane();
        }

        private Plane ComputeNearestPlane()
        {
            if (PlaneManager.Instance == null)
                return null;

            Vector3 cameraForward = _camera.transform.forward;

            Plane best = null;
            float bestAngle = float.PositiveInfinity;

            foreach (Plane plane in PlaneManager.Instance.Planes)
            {
                if (!PlaneFilter.IsRelevantAircraft(plane))
                    continue;

                if (plane.LocalState == null)
                    continue; // no usable direction yet

                Vector3 directionToPlane = plane.GetPredictedPosition();
                if (directionToPlane.sqrMagnitude < 1e-8f)
                    continue; // degenerate (plane "at" the origin)

                float angle = Vector3.Angle(cameraForward, directionToPlane);

                if (angle < bestAngle)
                {
                    bestAngle = angle;
                    best = plane;
                }
            }

            return best;
        }

        /// <summary>Commits NearestPlane as the selected plane. No-op if there's none.</summary>
        public void SelectNearestPlane()
        {
            if (NearestPlane == null || PlaneManager.Instance == null)
            {
                Debug.Log("We dont care");
                return;
            }

            PlaneManager.Instance.SetSelectedPlane(NearestPlane);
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