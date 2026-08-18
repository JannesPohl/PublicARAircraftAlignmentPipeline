using System;
using System.Collections;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace PlaneTracker
{
    /// <summary>
    /// Loads OpenSky OAuth2 client credentials (clientId/clientSecret) from
    /// StreamingAssets at startup.
    ///
    /// *** SECURITY NOTE: revisit before shipping *** StreamingAssets is
    /// unencrypted and bundled into the build -- clientSecret is extractable
    /// from the installed APK/IPA. Acceptable for now; before public release,
    /// move to a backend proxy that holds the secret server-side.
    ///
    /// Expected file: StreamingAssets/opensky_credentials.json
    /// { "clientId": "...", "clientSecret": "..." }
    /// Add this file to .gitignore; check in an .example.json with placeholders instead.
    /// </summary>
    public static class OpenSkyCredentialsLoader
    {
        private const string FileName = "opensky_credentials.json";

        public struct Credentials
        {
            public string ClientId;
            public string ClientSecret;
            public bool IsValid => !string.IsNullOrEmpty(ClientId) && !string.IsNullOrEmpty(ClientSecret);
        }

        /// <summary>Loads credentials from StreamingAssets. Run as a coroutine. Invokes onComplete with IsValid==false on failure.</summary>
        public static IEnumerator Load(Action<Credentials> onComplete)
        {
            string path = System.IO.Path.Combine(Application.streamingAssetsPath, FileName);

            // StreamingAssets is inside the compressed APK on Android, so use UnityWebRequest (works everywhere)
            using (UnityWebRequest request = UnityWebRequest.Get(path))
            {
                yield return request.SendWebRequest();

                if (request.result != UnityWebRequest.Result.Success)
                {
                    Debug.LogError($"[OpenSkyCredentialsLoader] Failed to read '{FileName}' from " +
                                    $"StreamingAssets: {request.error}. Authenticated OpenSky requests " +
                                    "will not be available.");
                    onComplete?.Invoke(default);
                    yield break;
                }

                Credentials credentials;
                try
                {
                    JObject json = JObject.Parse(request.downloadHandler.text);
                    credentials = new Credentials
                    {
                        ClientId = json["clientId"]?.Value<string>(),
                        ClientSecret = json["clientSecret"]?.Value<string>()
                    };
                }
                catch (Exception e)
                {
                    Debug.LogError($"[OpenSkyCredentialsLoader] Failed to parse '{FileName}': {e.Message}");
                    onComplete?.Invoke(default);
                    yield break;
                }

                if (!credentials.IsValid)
                {
                    Debug.LogError($"[OpenSkyCredentialsLoader] '{FileName}' is missing clientId and/or " +
                                    "clientSecret.");
                }

                onComplete?.Invoke(credentials);
            }
        }
    }
}