using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>
    /// Parses OpenSky's "All State Vectors" JSON into OpenSkyData instances.
    /// Uses Newtonsoft.Json since "states" is a JSON array of arrays with
    /// mixed types per row, which Unity's JsonUtility can't deserialize.
    /// </summary>
    public static class OpenSkyResponseParser
    {
        /// <summary>Parses a raw response body. Rows that fail to parse are skipped, not thrown, so one bad row doesn't discard the batch.</summary>
        public static List<OpenSkyData> Parse(string json)
        {
            var result = new List<OpenSkyData>();

            JObject root = JObject.Parse(json);
            if (root == null)
                return result;

            // top-level "time" field: validity timestamp for every row
            DateTimeOffset? responseTime = null;
            if (root["time"] != null && root["time"].Type == JTokenType.Integer)
            {
                responseTime = DateTimeOffset.FromUnixTimeSeconds(root["time"].Value<long>());
            }

            JToken states = root["states"];
            if (states == null || states.Type != JTokenType.Array)
                return result; // no aircraft in bounding box/time -- valid, not an error

            int totalRows = ((JArray)states).Count;

            foreach (JToken row in (JArray)states)
            {
                OpenSkyData data = ParseRow(row as JArray);
                if (data != null)
                {
                    data.ResponseTime = responseTime;
                    data.CallState = ApiCallState.Success;
                    result.Add(data);
                }
            }

            if (result.Count != totalRows)
            {
                Debug.LogWarning($"[OpenSkyResponseParser] Received {totalRows} state vector rows but only " +
                                  $"successfully parsed {result.Count}. See preceding errors for the " +
                                  "specific row(s) that failed.");
            }

            return result;
        }

        private static OpenSkyData ParseRow(JArray row)
        {
            // each row needs >= 17 fields (0-16); field 17 (category) only present if extended=1
            if (row == null || row.Count < 17)
                return null;

            try
            {
                var data = new OpenSkyData
                {
                    Icao24 = row[0].Value<string>(),
                    Callsign = NullIfEmpty(row[1].Value<string>())?.Trim(),
                    OriginCountry = row[2].Value<string>(),
                    TimePosition = ParseUnixSeconds(row[3]),
                    LastContact = ParseUnixSeconds(row[4]),
                    Longitude = ParseNullableFloat(row[5]),
                    Latitude = ParseNullableFloat(row[6]),
                    BaroAltitude = ParseNullableFloat(row[7]),
                    OnGround = row[8].Value<bool>(),
                    Velocity = ParseNullableFloat(row[9]),
                    TrueTrack = ParseNullableFloat(row[10]),
                    VerticalRate = ParseNullableFloat(row[11]),
                    Sensors = ParseIntArray(row[12] as JArray),
                    GeoAltitude = ParseNullableFloat(row[13]),
                    Squawk = NullIfEmpty(row[14].Value<string>()),
                    Spi = row[15].Value<bool>(),
                    PositionSource = (PositionSource)row[16].Value<int>()
                };

                // field 17 (category) only present when extended=1
                data.Category = row.Count > 17 && row[17].Type != JTokenType.Null
                    ? (AircraftCategory)row[17].Value<int>()
                    : AircraftCategory.NoInformation;

                if (string.IsNullOrEmpty(data.Icao24))
                    return null; // icao24 is the primary key; a row without one is unusable

                return data;
            }
            catch (Exception e)
            {
                // skip malformed row rather than break the whole fetch, but log loudly (a silent drop looks like legitimate missing data)
                Debug.LogError($"[OpenSkyResponseParser] Failed to parse state vector row: {e.Message}\n" +
                                $"Row content: {row?.ToString(Newtonsoft.Json.Formatting.None)}");
                return null;
            }
        }

        private static float? ParseNullableFloat(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return null;
            return token.Value<float>();
        }

        private static DateTimeOffset? ParseUnixSeconds(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                return null;
            return DateTimeOffset.FromUnixTimeSeconds(token.Value<long>());
        }

        private static int[] ParseIntArray(JArray array)
        {
            if (array == null)
                return null;

            var result = new int[array.Count];
            for (int i = 0; i < array.Count; i++)
                result[i] = array[i].Value<int>();
            return result;
        }

        private static string NullIfEmpty(string s)
        {
            return string.IsNullOrEmpty(s) ? null : s;
        }
    }
}