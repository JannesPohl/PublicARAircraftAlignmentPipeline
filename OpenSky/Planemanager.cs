using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Networking;

namespace PlaneTracker
{
    /// <summary>
    /// Singleton owning the full collection of known Plane instances and
    /// fetching updates from OpenSky's "All State Vectors" endpoint. No
    /// return value/callback for fetch results -- read from Planes/
    /// PlanesByIcao24 afterwards.
    ///
    /// Planes are evicted automatically: after each fetch, any plane whose
    /// ResponseTime exceeds MaxPlaneAgeSeconds is removed, whether or not
    /// it appeared in that fetch. A Plane reference held elsewhere can
    /// become orphaned -- don't assume a previously-seen icao24 stays available.
    /// </summary>
    public class PlaneManager : MonoBehaviour
    {
        public static PlaneManager Instance { get; private set; }

        public enum FetchStatus
        {
            Idle,
            InProgress,
            Success,
            Failed
        }

        [Header("OpenSky Authentication")]
        [Tooltip("If true, calls are authenticated via OpenSkyAuthenticator (higher rate limits, more history). If false, requests are anonymous.")]
        [SerializeField] private bool useAuthentication = false;

        [Header("Request Settings")]
        [Tooltip("Timeout for the OpenSky HTTP request, in seconds.")]
        [SerializeField] private float requestTimeoutSeconds = 20f;

        [Header("Plane Retention")]
        [Tooltip("A plane is removed once its OpenSky data exceeds this age, regardless of the most recent fetch.")]
        [SerializeField] private float maxPlaneAgeSeconds = 30f;

        private float MaxPlaneAgeSeconds => maxPlaneAgeSeconds;

        private const string OpenSkyBaseUrl = "https://opensky-network.org/api/states/all";

        private readonly Dictionary<string, Plane> _planesByIcao24 = new Dictionary<string, Plane>();

        /// <summary>All currently-known planes, keyed by icao24. See class remarks on automatic eviction.</summary>
        public IReadOnlyDictionary<string, Plane> PlanesByIcao24 => _planesByIcao24;

        /// <summary>All currently-known planes as a flat list.</summary>
        public IEnumerable<Plane> Planes => _planesByIcao24.Values;

        /// <summary>The single selected plane, or null. Setting replaces any previous selection. Cleared automatically if evicted -- never dangles.</summary>
        public Plane SelectedPlane { get; private set; }

        /// <summary>Fired whenever SelectedPlane changes, including to null. Subscribers receive the new selection.</summary>
        public event Action<Plane> OnSelectedPlaneChanged;

        /// <summary>Sets the selected plane, or null to clear. No-op if already the current selection.</summary>
        public void SetSelectedPlane(Plane plane)
        {
            if (SelectedPlane == plane)
                return;

            SelectedPlane = plane;
            OnSelectedPlaneChanged?.Invoke(plane);
        }

        public FetchStatus Status { get; private set; } = FetchStatus.Idle;

        /// <summary>Whether PlaneManager is configured for authenticated requests. Unauthenticated requests silently ignore extended=1 and never populate AircraftCategory.</summary>
        public bool IsAuthenticated => useAuthentication;

        /// <summary>Fired after each fetch attempt completes, whether it succeeded or failed.</summary>
        public event Action<FetchStatus> OnFetchCompleted;

        private Coroutine _fetchRoutine;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject);
        }

        /// <summary>Triggers a fetch of state vectors within a bounding box centered on (centerLat, centerLon). Updates Planes/PlanesByIcao24 in place; no return value -- use OnFetchCompleted/Status. Ignored if a fetch is already in progress.</summary>
        /// <param name="centerLat">Center latitude of the query area, e.g. from LocationManager.Instance.Latitude.</param>
        /// <param name="centerLon">Center longitude of the query area, e.g. from LocationManager.Instance.Longitude.</param>
        /// <param name="boundingBoxWidthMeters">Approximate east-west size of the query area, in meters.</param>
        /// <param name="boundingBoxHeightMeters">Approximate north-south size of the query area, in meters.</param>
        /// <param name="icao24Filter">Optional: restrict results to specific icao24 addresses.</param>
        /// <param name="includeCategory">If true, also requests aircraft category (OpenSky's extended=1).</param>
        public void FetchStateVectors(
            double centerLat,
            double centerLon,
            float boundingBoxWidthMeters,
            float boundingBoxHeightMeters,
            IEnumerable<string> icao24Filter = null,
            bool includeCategory = false)
        {
            if (_fetchRoutine != null)
            {
                Debug.LogWarning("[PlaneManager] Fetch already in progress; ignoring new request.");
                return;
            }

            GeoBoundingBox box = GeoMath.CreateBoundingBox(
                centerLat, centerLon, boundingBoxWidthMeters, boundingBoxHeightMeters);

            _fetchRoutine = StartCoroutine(
                FetchStateVectorsRoutine(box, icao24Filter, includeCategory));
        }

        private IEnumerator FetchStateVectorsRoutine(
            GeoBoundingBox box, IEnumerable<string> icao24Filter, bool includeCategory)
        {
            Status = FetchStatus.InProgress;

            string bearerToken = null;

            if (useAuthentication)
            {
                if (OpenSkyAuthenticator.Instance == null)
                {
                    Debug.LogError(
                        "[PlaneManager] useAuthentication is enabled but no OpenSkyAuthenticator " +
                        "exists in the scene. Add one, or disable useAuthentication to fall back to " +
                        "anonymous requests.");
                    Status = FetchStatus.Failed;
                    _fetchRoutine = null;
                    OnFetchCompleted?.Invoke(Status);
                    yield break;
                }

                bool tokenResolved = false;
                OpenSkyAuthenticator.Instance.GetValidToken(token =>
                {
                    bearerToken = token;
                    tokenResolved = true;
                });

                while (!tokenResolved)
                {
                    yield return null;
                }

                if (string.IsNullOrEmpty(bearerToken))
                {
                    Debug.LogError(
                        "[PlaneManager] Could not obtain a valid OpenSky bearer token; aborting fetch. " +
                        "See OpenSkyAuthenticator logs above for the underlying cause.");
                    Status = FetchStatus.Failed;
                    _fetchRoutine = null;
                    OnFetchCompleted?.Invoke(Status);
                    yield break;
                }
            }
            // anonymous requests are rate-limited more strictly by OpenSky; no Authorization header sent

            string url = BuildRequestUrl(box, icao24Filter, includeCategory);

            using (UnityWebRequest request = UnityWebRequest.Get(url))
            {
                request.timeout = Mathf.CeilToInt(requestTimeoutSeconds);

                if (useAuthentication)
                {
                    request.SetRequestHeader("Authorization", "Bearer " + bearerToken);
                }

                yield return request.SendWebRequest();

                if (request.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogError($"[PlaneManager] OpenSky request failed: {request.error} " +
                                    $"(HTTP {request.responseCode})");
                    Status = FetchStatus.Failed;
                }
                else
                {
                    ApplyResponse(request.downloadHandler.text);
                    Status = FetchStatus.Success;
                }
            }

            _fetchRoutine = null;
            OnFetchCompleted?.Invoke(Status);
        }

        private void ApplyResponse(string json)
        {
            List<OpenSkyData> freshData = OpenSkyResponseParser.Parse(json);

            foreach (OpenSkyData data in freshData)
            {
                if (_planesByIcao24.TryGetValue(data.Icao24, out Plane existingPlane))
                {
                    existingPlane.UpdateFromOpenSky(data);
                }
                else
                {
                    _planesByIcao24[data.Icao24] = new Plane(data);
                }
            }

            EvictStalePlanes();
        }

        /// <summary>Removes any plane whose ResponseTime exceeds MaxPlaneAgeSeconds, whether or not it appeared in the most recent fetch. Runs after every applied fetch.</summary>
        private void EvictStalePlanes()
        {
            DateTimeOffset cutoff = DateTimeOffset.UtcNow.AddSeconds(-MaxPlaneAgeSeconds);

            // snapshot keys before removing while iterating
            foreach (string icao24 in new List<string>(_planesByIcao24.Keys))
            {
                Plane plane = _planesByIcao24[icao24];
                DateTimeOffset? responseTime = plane.OpenSky.ResponseTime;

                // no ResponseTime at all (shouldn't normally happen) is treated as stale
                bool isStale = !responseTime.HasValue || responseTime.Value < cutoff;

                if (isStale)
                {
                    if (SelectedPlane == plane)
                    {
                        // never leave SelectedPlane dangling on a stale plane
                        SetSelectedPlane(null);
                    }

                    _planesByIcao24.Remove(icao24);
                }
            }
        }

        private string BuildRequestUrl(GeoBoundingBox box, IEnumerable<string> icao24Filter, bool includeCategory)
        {
            var url = new System.Text.StringBuilder(OpenSkyBaseUrl);
            url.Append("?lamin=").Append(box.LatMin.ToString(System.Globalization.CultureInfo.InvariantCulture));
            url.Append("&lomin=").Append(box.LonMin.ToString(System.Globalization.CultureInfo.InvariantCulture));
            url.Append("&lamax=").Append(box.LatMax.ToString(System.Globalization.CultureInfo.InvariantCulture));
            url.Append("&lomax=").Append(box.LonMax.ToString(System.Globalization.CultureInfo.InvariantCulture));

            if (includeCategory)
            {
                url.Append("&extended=1");
            }

            if (icao24Filter != null)
            {
                foreach (string icao24 in icao24Filter)
                {
                    if (!string.IsNullOrEmpty(icao24))
                    {
                        url.Append("&icao24=").Append(UnityWebRequest.EscapeURL(icao24));
                    }
                }
            }

            return url.ToString();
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