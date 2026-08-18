using System;
using System.Collections;
using UnityEngine;
using UnityEngine.Networking;
using Newtonsoft.Json.Linq;
using PlaneTracker;
#if PLATFORM_ANDROID
using UnityEngine.Android;
#endif

/// <summary>
/// Singleton managing device GPS location across iOS and Android. Requests
/// only coarse location permission. Exposes lat/lon/alt/accuracy/status via
/// LocationManager.Instance.
///
/// TWO-PHASE ACCURACY STRATEGY (replaces "accept every reading
/// unconditionally", which could overwrite a good fix with a worse one):
///
///   REFINING: Input.location.Start(refiningDesiredAccuracyMeters, 0)
///   (every reading, regardless of movement) so the receiver can sharpen
///   its fix while stationary. A reading is accepted only if its
///   HorizontalAccuracy is STRICTLY better than the phase's best so far
///   (ties don't count). If convergenceTimeoutSeconds passes with no
///   improvement, transition to SETTLED.
///
///   SETTLED: Input.location.Start(settledDesiredAccuracyMeters,
///   settledUpdateDistanceMeters) so the OS won't notify again until the
///   device moves meaningfully (saves battery). The first reading here is
///   always accepted unconditionally (the 50m distance filter already
///   implies real movement) and immediately transitions back to REFINING.
///
/// PHASE TRANSITIONS always do a full Stop() -> settle delay -> Start()
/// cycle -- restarting too quickly can return stale/cached data, which
/// would corrupt the accuracy comparison.
///
/// ALTITUDE SOURCE: primarily the OpenTopoData REST API
/// (https://www.opentopodata.org/), a ground-elevation lookup; GPS-reported
/// altitude is only a fallback. A query triggers whenever position has
/// moved elevationQueryMinMovementMeters (default 50m) since the last
/// attempt, using OpenTopoData's Multi Datasets feature
/// (elevationDatasetChain, default "eudem25m,ned10m,mapzen") to try
/// Europe's high-res dataset, then USA's, then global -- all in one
/// request. See QueryElevationRoutine for the fallback behavior.
/// </summary>
public class LocationManager : MonoBehaviour
{
    public static LocationManager Instance { get; private set; }

    public enum LocationStatus
    {
        NotStarted,
        InitializingService,
        WaitingForPermission,
        PermissionDenied,
        ServiceDisabled,
        TimedOut,
        Running,
        Failed
    }

    /// <summary>Which two-phase accuracy strategy phase is active. See class remarks.</summary>
    public enum LocationPhase
    {
        /// <summary>Requesting every update, only accepting strictly-improving accuracy, until convergenceTimeoutSeconds passes unimproved.</summary>
        Refining,
        /// <summary>Gated on ~settledUpdateDistanceMeters of movement -- waiting for the next relocation, then back to Refining.</summary>
        Settled
    }

    [Header("Refining Phase Settings")]
    [Tooltip("Desired accuracy (meters) during Refining.")]
    [SerializeField] private float refiningDesiredAccuracyMeters = 10f;
    [Tooltip("Update distance filter during Refining, in meters -- 0 means accept every update so accuracy can converge while stationary.")]
    [SerializeField] private float refiningUpdateDistanceMeters = 0f;
    [Tooltip("If HorizontalAccuracy hasn't strictly improved for this many seconds during Refining, transition to Settled.")]
    [SerializeField] private float convergenceTimeoutSeconds = 5f;

    [Header("Settled Phase Settings")]
    [Tooltip("Desired accuracy (meters) during Settled.")]
    [SerializeField] private float settledDesiredAccuracyMeters = 10f;
    [Tooltip("Update distance filter during Settled, in meters -- the OS won't notify again until the device moves at least this far.")]
    [SerializeField] private float settledUpdateDistanceMeters = 50f;

    [Header("Phase Transition Settings")]
    [Tooltip("Delay between Input.location.Stop() and the following Start() on every transition, in seconds -- avoids restarting too quickly and getting stale/cached data.")]
    [SerializeField] private float phaseTransitionSettleDelaySeconds = 0.75f;

    [Header("Elevation (OpenTopoData) Settings")]
    [Tooltip("Altitude is primarily sourced from OpenTopoData, GPS altitude is only a fallback (see class remarks). Distance the position must move since the last query before triggering a new one, in meters.")]
    [SerializeField] private float elevationQueryMinMovementMeters = 50f;
    [Tooltip("OpenTopoData dataset chain, comma-separated (server tries each in order, one HTTP request, returns whichever answers first): eudem25m (Europe, 25m) -> ned10m (USA, ~10m) -> mapzen (global, ~30m, final fallback before using GPS altitude).")]
    [SerializeField] private string elevationDatasetChain = "eudem25m,ned10m,mapzen";
    [Tooltip("Timeout for the OpenTopoData HTTP request, in seconds.")]
    [SerializeField] private float elevationRequestTimeoutSeconds = 10f;

    [Header("Service Settings")]
    [Tooltip("How long to wait for the location service to initialize before giving up, in seconds.")]
    [SerializeField] private float initializationTimeout = 30f;

    [Tooltip("If true, starts querying automatically on Start(). Otherwise call StartLocationService() manually.")]
    [SerializeField] private bool autoStart = true;

#if UNITY_EDITOR
    [Header("Editor Debug Location")]
    [Tooltip("Used instead of real device GPS when running in the Unity Editor.")]
    [SerializeField] private double editorDefaultLatitude = 52.5200;   // e.g. Berlin
    [SerializeField] private double editorDefaultLongitude = 13.4050;
    [SerializeField] private double editorDefaultAltitude = 267;
#endif

    public LocationStatus Status { get; private set; } = LocationStatus.NotStarted;

    /// <summary>Which two-phase strategy phase is active. See class remarks and LocationPhase.</summary>
    public LocationPhase CurrentPhase { get; private set; } = LocationPhase.Refining;

    public double Latitude { get; private set; }
    public double Longitude { get; private set; }
    public double Altitude { get; private set; }
    public float HorizontalAccuracy { get; private set; }
    public float VerticalAccuracy { get; private set; }
    public double Timestamp { get; private set; }
    public bool HasFix { get; private set; }

    /// <summary>Fired every time a new reading is accepted (see class remarks on acceptance).</summary>
    public event Action<LocationInfo> OnLocationUpdated;

    /// <summary>Fired when status changes (permission denied, service disabled, timed out, etc.).</summary>
    public event Action<LocationStatus> OnStatusChanged;

    /// <summary>Fired every time CurrentPhase changes (Refining &lt;-&gt; Settled).</summary>
    public event Action<LocationPhase> OnPhaseChanged;

    private Coroutine _routine;

    // Refining-phase-only state: best (smallest) HorizontalAccuracy seen since entering, and time since it last improved. Reset on re-entering Refining.
    private float _bestAccuracyThisRefiningPhase;
    private float _timeSinceLastImprovement;

    // coroutines can't return a value normally, so this field-then-check pattern gets a "did this succeed" result out
    private bool _lastServiceStartSucceeded;

    // --- OpenTopoData elevation query state ---
    // lat/lon of the most recent query ATTEMPT (successful or failed -- a failed attempt still
    // updates this, avoiding repeated hammering of a location the API can't answer). Null until the first attempt.
    private (double lat, double lon)? _lastElevationQueryPosition;
    private bool _elevationQueryInFlight;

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

    private void Start()
    {
        if (autoStart)
        {
            StartLocationService();
        }
    }

    /// <summary>(Re)starts permission checks and location querying. Safe to call multiple times; ignored if already running.</summary>
    public void StartLocationService()
    {
        if (_routine != null)
        {
            return;
        }
#if UNITY_EDITOR
        // skip real GPS in-editor -- use the inspector-configured default location instead
        Latitude = editorDefaultLatitude;
        Longitude = editorDefaultLongitude;
        Altitude = editorDefaultAltitude;
        HorizontalAccuracy = 0f;
        VerticalAccuracy = 0f;
        Timestamp = 0;
        HasFix = true;

        Debug.Log($"[LocationManager] Running in Editor — using default location " +
                  $"({Latitude}, {Longitude}) instead of real GPS.");

        SetStatus(LocationStatus.Running);
        return;
#else
    _routine = StartCoroutine(LocationRoutine());
#endif
    }

    /// <summary>Stops the location service and any active coroutine.</summary>
    public void StopLocationService()
    {
        if (_routine != null)
        {
            StopCoroutine(_routine);
            _routine = null;
        }

        if (Input.location.status == LocationServiceStatus.Running ||
            Input.location.status == LocationServiceStatus.Initializing)
        {
            Input.location.Stop();
        }

        SetStatus(LocationStatus.NotStarted);
    }

    private IEnumerator LocationRoutine()
    {
        // --- Step 1: Runtime permission request ---
        // iOS triggers the native prompt automatically on first Input.location.Start(); no manual
        // request needed. Android 6+ requires an explicit runtime permission request first.

#if PLATFORM_ANDROID
        if (!Permission.HasUserAuthorizedPermission(Permission.FineLocation) &&
            !Permission.HasUserAuthorizedPermission(Permission.CoarseLocation))
        {
            SetStatus(LocationStatus.WaitingForPermission);

            // request COARSE only -- avoids Android 12+'s separate "precise location" dialog; coarse is sufficient
            bool permissionResultReceived = false;
            bool permissionGranted = false;

            var callbacks = new PermissionCallbacks();
            callbacks.PermissionGranted += (permissionName) =>
            {
                permissionGranted = true;
                permissionResultReceived = true;
            };
            callbacks.PermissionDenied += (permissionName) =>
            {
                permissionGranted = false;
                permissionResultReceived = true;
            };
            callbacks.PermissionDeniedAndDontAskAgain += (permissionName) =>
            {
                permissionGranted = false;
                permissionResultReceived = true;
            };

            Permission.RequestUserPermission(Permission.CoarseLocation, callbacks);

            // wait for the async callback (Android permission dialog is non-blocking)
            float waitTimer = 0f;
            const float permissionWaitTimeout = 60f; // generous, user is interacting with a dialog
            while (!permissionResultReceived && waitTimer < permissionWaitTimeout)
            {
                waitTimer += Time.deltaTime;
                yield return null;
            }

            if (!permissionGranted)
            {
                SetStatus(LocationStatus.PermissionDenied);
                _routine = null;
                yield break;
            }
        }
#endif

        // on iOS, Application.HasUserAuthorization / Input.location.Start() triggers the native
        // prompt on first use; this checks for a previous denial (no prompt re-appears then)
#if PLATFORM_IOS
        if (!Application.HasUserAuthorization(UserAuthorization.FineLocation))
        {
            SetStatus(LocationStatus.WaitingForPermission);

            yield return Application.RequestUserAuthorization(UserAuthorization.FineLocation);

            if (!Application.HasUserAuthorization(UserAuthorization.FineLocation))
            {
                SetStatus(LocationStatus.PermissionDenied);
                _routine = null;
                yield break;
            }
        }
#endif

        // --- Step 2: Check if location services are enabled on the device at all ---
        if (!Input.location.isEnabledByUser)
        {
            SetStatus(LocationStatus.ServiceDisabled);
            _routine = null;
            yield break;
        }

        // --- Step 3: Refining/Settled phase loop, forever (until StopLocationService) ---
        // start in Refining -- a fresh launch has no prior fix, so refine from scratch
        CurrentPhase = LocationPhase.Refining;
        ResetRefiningPhaseState();

        while (true)
        {
            yield return StartLocationServiceForCurrentPhase();

            if (!_lastServiceStartSucceeded)
            {
                _routine = null;
                yield break;
            }

            SetStatus(LocationStatus.Running);

            // --- Read location continuously until a phase transition is warranted ---
            bool shouldTransition = false;

            while (!shouldTransition)
            {
                if (Input.location.status != LocationServiceStatus.Running)
                {
                    // service dropped out from under us -- stop entirely rather than loop against a dead service
                    SetStatus(LocationStatus.Failed);
                    _routine = null;
                    yield break;
                }

                LocationInfo info = Input.location.lastData;
                bool isNewReading = !HasFix || Math.Abs(info.timestamp - Timestamp) > double.Epsilon;

                if (isNewReading)
                {
                    shouldTransition = ProcessReading(info);
                }

                if (!shouldTransition)
                {
                    if (CurrentPhase == LocationPhase.Refining)
                    {
                        _timeSinceLastImprovement += Time.deltaTime;
                        if (_timeSinceLastImprovement >= convergenceTimeoutSeconds && HasFix)
                        {
                            // converged -- no improvement for the timeout duration
                            shouldTransition = true;
                        }
                    }

                    if (!shouldTransition)
                    {
                        yield return null;
                    }
                }
            }

            // --- Phase transition: Stop -> settle delay -> loop restarts Start() at the top ---
            CurrentPhase = CurrentPhase == LocationPhase.Refining ? LocationPhase.Settled : LocationPhase.Refining;
            OnPhaseChanged?.Invoke(CurrentPhase);

            if (CurrentPhase == LocationPhase.Refining)
            {
                // re-entering Refining after detecting movement -- reset convergence tracking
                ResetRefiningPhaseState();
            }

            Input.location.Stop();
            yield return new WaitForSeconds(phaseTransitionSettleDelaySeconds);
        }
    }

    /// <summary>Starts (or restarts) Input.location with the current phase's parameters, and waits for initialization. Sets _lastServiceStartSucceeded for the caller to check after yielding.</summary>
    private IEnumerator StartLocationServiceForCurrentPhase()
    {
        _lastServiceStartSucceeded = false;

        SetStatus(LocationStatus.InitializingService);

        float desiredAccuracy = CurrentPhase == LocationPhase.Refining
            ? refiningDesiredAccuracyMeters
            : settledDesiredAccuracyMeters;
        float updateDistance = CurrentPhase == LocationPhase.Refining
            ? refiningUpdateDistanceMeters
            : settledUpdateDistanceMeters;

        Input.location.Start(desiredAccuracy, updateDistance);

        float initTimer = 0f;
        while (Input.location.status == LocationServiceStatus.Initializing &&
               initTimer < initializationTimeout)
        {
            initTimer += Time.deltaTime;
            yield return null;
        }

        if (Input.location.status == LocationServiceStatus.Failed)
        {
            SetStatus(LocationStatus.Failed);
            yield break;
        }

        if (Input.location.status != LocationServiceStatus.Running)
        {
            // initialization took too long
            Input.location.Stop();
            SetStatus(LocationStatus.TimedOut);
            yield break;
        }

        _lastServiceStartSucceeded = true;
    }

    private void ResetRefiningPhaseState()
    {
        _bestAccuracyThisRefiningPhase = float.PositiveInfinity;
        _timeSinceLastImprovement = 0f;
    }

    /// <summary>
    /// Processes one reading per the current phase's acceptance rule,
    /// returning true if it warrants an immediate phase transition.
    ///   Refining: accepted (timer reset) only if horizontalAccuracy is
    ///   STRICTLY smaller than the phase's best so far (ties don't reset
    ///   the timer). Never itself triggers a transition -- always false.
    ///   Settled: accepted unconditionally (a reading arriving at all
    ///   already implies ~settledUpdateDistanceMeters of movement) --
    ///   always true.
    /// </summary>
    private bool ProcessReading(LocationInfo info)
    {
        if (CurrentPhase == LocationPhase.Refining)
        {
            if (info.horizontalAccuracy < _bestAccuracyThisRefiningPhase)
            {
                _bestAccuracyThisRefiningPhase = info.horizontalAccuracy;
                _timeSinceLastImprovement = 0f;
                AcceptReading(info);
            }
            // rejected (non-improving) readings are silently ignored -- ties don't count

            return false;
        }

        // Settled phase -- unconditional accept, always transitions
        AcceptReading(info);
        return true;
    }

    private void AcceptReading(LocationInfo info)
    {
        Latitude = info.latitude;
        Longitude = info.longitude;
        Altitude = info.altitude; // GPS-reported altitude -- the fallback; may be overwritten by OpenTopoData below
        HorizontalAccuracy = info.horizontalAccuracy;
        VerticalAccuracy = info.verticalAccuracy;
        Timestamp = info.timestamp;
        HasFix = true;

        OnLocationUpdated?.Invoke(info);

        TryTriggerElevationQuery(info.latitude, info.longitude);
    }

    /// <summary>Triggers a new OpenTopoData query if position moved at least elevationQueryMinMovementMeters since the last attempt, or none has been made yet. No-op if a query is already in flight.</summary>
    private void TryTriggerElevationQuery(double latitude, double longitude)
    {
        if (_elevationQueryInFlight)
            return;

        bool shouldQuery;
        if (!_lastElevationQueryPosition.HasValue)
        {
            shouldQuery = true; // first-ever fix -- nothing to compare against yet
        }
        else
        {
            double distanceMeters = GeoMath.HorizontalDistanceMeters(
                _lastElevationQueryPosition.Value.lat, _lastElevationQueryPosition.Value.lon,
                latitude, longitude);
            shouldQuery = distanceMeters >= elevationQueryMinMovementMeters;
        }

        if (shouldQuery)
        {
            StartCoroutine(QueryElevationRoutine(latitude, longitude));
        }
    }

    /// <summary>
    /// Queries OpenTopoData for elevation at (latitude, longitude), using
    /// elevationDatasetChain as ONE request (OpenTopoData tries each
    /// dataset server-side until one answers).
    ///
    /// On success, overwrites Altitude. On any failure (network error,
    /// non-OK HTTP, non-OK OpenTopoData status, or null elevation),
    /// Altitude is left as the GPS fallback. Either way,
    /// _lastElevationQueryPosition updates, so a failed attempt still
    /// prevents re-querying the same spot until further movement.
    ///
    /// NOTE: OpenTopoData's eudem25m dataset has a known, unresolved edge
    /// case (GitHub issue #24) where it can spuriously error for
    /// coordinates genuinely within its bounds, due to a raster-tiling
    /// quirk -- which is why any non-OK status here just falls through to
    /// GPS altitude rather than being surfaced as a hard error.
    /// </summary>
    private IEnumerator QueryElevationRoutine(double latitude, double longitude)
    {
        _elevationQueryInFlight = true;
        _lastElevationQueryPosition = (latitude, longitude);

        string url = $"https://api.opentopodata.org/v1/{elevationDatasetChain}" +
                      $"?locations={latitude.ToString(System.Globalization.CultureInfo.InvariantCulture)}," +
                      $"{longitude.ToString(System.Globalization.CultureInfo.InvariantCulture)}";

        using (UnityWebRequest request = UnityWebRequest.Get(url))
        {
            request.timeout = Mathf.CeilToInt(elevationRequestTimeoutSeconds);

            yield return request.SendWebRequest();

            if (request.result != UnityWebRequest.Result.Success)
            {
                Debug.LogWarning($"[LocationManager] OpenTopoData request failed: {request.error} " +
                                  $"(HTTP {request.responseCode}) -- falling back to GPS altitude.");
                _elevationQueryInFlight = false;
                yield break;
            }

            try
            {
                JObject root = JObject.Parse(request.downloadHandler.text);
                string status = root["status"]?.Value<string>();

                if (status != "OK")
                {
                    string error = root["error"]?.Value<string>() ?? "(no error message)";
                    Debug.LogWarning($"[LocationManager] OpenTopoData returned status='{status}': {error} " +
                                      "-- falling back to GPS altitude.");
                    _elevationQueryInFlight = false;
                    yield break;
                }

                JArray results = root["results"] as JArray;
                JToken firstResult = results != null && results.Count > 0 ? results[0] : null;
                JToken elevationToken = firstResult?["elevation"];

                if (elevationToken == null || elevationToken.Type == JTokenType.Null)
                {
                    Debug.LogWarning("[LocationManager] OpenTopoData returned a null elevation for the full " +
                                      $"dataset chain ({elevationDatasetChain}) at this location -- falling back to GPS altitude.");
                    _elevationQueryInFlight = false;
                    yield break;
                }

                double elevation = elevationToken.Value<double>();
                Altitude = elevation;

                string datasetUsed = firstResult["dataset"]?.Value<string>() ?? "(unknown)";
                Debug.Log($"[LocationManager] OpenTopoData elevation: {elevation:F1}m (dataset: {datasetUsed}).");
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[LocationManager] Failed to parse OpenTopoData response: {e.Message} " +
                                  "-- falling back to GPS altitude.");
            }
        }

        _elevationQueryInFlight = false;
    }

    private void SetStatus(LocationStatus newStatus)
    {
        if (Status == newStatus)
        {
            return;
        }
        Status = newStatus;
        OnStatusChanged?.Invoke(newStatus);
    }

    private void OnDestroy()
    {
        if (Instance == this)
        {
            if (Input.location.status == LocationServiceStatus.Running ||
                Input.location.status == LocationServiceStatus.Initializing)
            {
                Input.location.Stop();
            }
            Instance = null;
        }
    }
}