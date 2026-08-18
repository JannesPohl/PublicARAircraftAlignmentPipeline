using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace PlaneTracker
{
    /// <summary>
    /// Owns OpenSky's OAuth2 client-credentials token exchange/refresh.
    /// Callers ask for a valid token via GetValidToken().
    ///
    /// Confirmed against OpenSky's docs/reference client:
    ///   POST https://auth.opensky-network.org/auth/realms/opensky-network/protocol/openid-connect/token
    ///   Content-Type: application/x-www-form-urlencoded
    ///   Body: grant_type=client_credentials&client_id=...&client_secret=...
    ///   Response JSON: { "access_token": "...", "expires_in": 1800, ... }
    /// Tokens last ~30 min; a 401 means the token expired.
    /// </summary>
    public class OpenSkyAuthenticator : MonoBehaviour
    {
        public static OpenSkyAuthenticator Instance { get; private set; }

        private const string TokenEndpointUrl =
            "https://auth.opensky-network.org/auth/realms/opensky-network/protocol/openid-connect/token";

        [Tooltip("Seconds before a token's known expiry to treat it as expired and proactively refresh.")]
        [SerializeField] private float tokenExpiryMarginSeconds = 30f;

        [Tooltip("Timeout for the token request, in seconds.")]
        [SerializeField] private float requestTimeoutSeconds = 20f;

        private OpenSkyCredentialsLoader.Credentials _credentials;
        private bool _credentialsLoaded;

        private string _accessToken;
        private DateTimeOffset? _expiresAtUtc;

        private Coroutine _tokenRoutine;
        private readonly List<Action<string>> _pendingCallbacks = new List<Action<string>>();

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            DontDestroyOnLoad(gameObject);

            StartCoroutine(OpenSkyCredentialsLoader.Load(OnCredentialsLoaded));
        }

        private void OnCredentialsLoaded(OpenSkyCredentialsLoader.Credentials credentials)
        {
            _credentials = credentials;
            _credentialsLoaded = true;

            if (!credentials.IsValid)
            {
                Debug.LogWarning("[OpenSkyAuthenticator] No valid credentials loaded; authenticated " +
                                  "OpenSky requests will fail until this is resolved.");
            }
        }

        /// <summary>Returns a valid bearer token via callback, fetching/refreshing if needed. Simultaneous callers are coalesced into one request. Callback gets null on failure.</summary>
        public void GetValidToken(Action<string> onToken)
        {
            if (onToken == null)
                return;

            if (IsTokenValid())
            {
                onToken(_accessToken);
                return;
            }

            _pendingCallbacks.Add(onToken);

            if (_tokenRoutine == null)
            {
                _tokenRoutine = StartCoroutine(FetchTokenRoutine());
            }
        }

        private bool IsTokenValid()
        {
            if (string.IsNullOrEmpty(_accessToken) || _expiresAtUtc == null)
                return false;

            DateTimeOffset marginedExpiry = _expiresAtUtc.Value.AddSeconds(-tokenExpiryMarginSeconds);
            return DateTimeOffset.UtcNow < marginedExpiry;
        }

        private IEnumerator FetchTokenRoutine()
        {
            // credentials load asynchronously; wait briefly if not yet resolved
            float waitTimer = 0f;
            const float credentialsWaitTimeout = 10f;
            while (!_credentialsLoaded && waitTimer < credentialsWaitTimeout)
            {
                waitTimer += Time.deltaTime;
                yield return null;
            }

            if (!_credentials.IsValid)
            {
                Debug.LogError("[OpenSkyAuthenticator] Cannot fetch token: credentials not loaded or invalid.");
                CompletePending(null);
                yield break;
            }

            var form = new WWWForm();
            form.AddField("grant_type", "client_credentials");
            form.AddField("client_id", _credentials.ClientId);
            form.AddField("client_secret", _credentials.ClientSecret);

            using (UnityWebRequest request = UnityWebRequest.Post(TokenEndpointUrl, form))
            {
                request.timeout = Mathf.CeilToInt(requestTimeoutSeconds);

                yield return request.SendWebRequest();

                if (request.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogError($"[OpenSkyAuthenticator] Token request failed: {request.error} " +
                                    $"(HTTP {request.responseCode})");
                    CompletePending(null);
                    yield break;
                }

                try
                {
                    JObject json = JObject.Parse(request.downloadHandler.text);
                    string token = json["access_token"]?.Value<string>();
                    int? expiresInSeconds = json["expires_in"]?.Value<int>();

                    if (string.IsNullOrEmpty(token) || expiresInSeconds == null)
                    {
                        Debug.LogError("[OpenSkyAuthenticator] Token response missing access_token or expires_in.");
                        CompletePending(null);
                        yield break;
                    }

                    _accessToken = token;
                    _expiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds.Value);

                    CompletePending(_accessToken);
                }
                catch (Exception e)
                {
                    Debug.LogError($"[OpenSkyAuthenticator] Failed to parse token response: {e.Message}");
                    CompletePending(null);
                }
            }
        }

        private void CompletePending(string token)
        {
            List<Action<string>> callbacks = new List<Action<string>>(_pendingCallbacks);
            _pendingCallbacks.Clear();
            _tokenRoutine = null;

            foreach (Action<string> callback in callbacks)
            {
                callback?.Invoke(token);
            }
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