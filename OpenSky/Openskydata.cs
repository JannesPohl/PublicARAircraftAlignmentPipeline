using System;

namespace PlaneTracker
{
    /// <summary>
    /// Data returned by OpenSky's "All State Vectors" endpoint for a single
    /// aircraft. Field order/meaning matches the documented state vector array:
    /// https://openskynetwork.github.io/opensky-api/rest.html#all-state-vectors
    /// </summary>
    [Serializable]
    public class OpenSkyData
    {
        /// <summary>Index 0. Unique ICAO 24-bit address of the transponder (hex string). Never null.</summary>
        public string Icao24;

        /// <summary>Index 1. Callsign of the vehicle (8 chars). Null if none received.</summary>
        public string Callsign;

        /// <summary>Index 2. Country name inferred from the ICAO 24-bit address.</summary>
        public string OriginCountry;

        /// <summary>Index 3. Time of last position update. Null if no position report within the last 15s.</summary>
        public DateTimeOffset? TimePosition;

        /// <summary>Index 4. Time of last update of any kind for this transponder.</summary>
        public DateTimeOffset? LastContact;

        /// <summary>Index 5. WGS-84 longitude in decimal degrees.</summary>
        public float? Longitude;

        /// <summary>Index 6. WGS-84 latitude in decimal degrees.</summary>
        public float? Latitude;

        /// <summary>Index 7. Barometric altitude in meters.</summary>
        public float? BaroAltitude;

        /// <summary>Index 8. Whether the position was retrieved from a surface position report.</summary>
        public bool OnGround;

        /// <summary>Index 9. Velocity over ground in m/s.</summary>
        public float? Velocity;

        /// <summary>Index 10. True track in decimal degrees clockwise from north (north = 0°).</summary>
        public float? TrueTrack;

        /// <summary>Index 11. Vertical rate in m/s. Positive = climbing, negative = descending.</summary>
        public float? VerticalRate;

        /// <summary>Index 12. IDs of the receivers which contributed to this state vector. Null if unfiltered.</summary>
        public int[] Sensors;

        /// <summary>Index 13. Geometric altitude in meters.</summary>
        public float? GeoAltitude;

        /// <summary>Index 14. Transponder squawk code.</summary>
        public string Squawk;

        /// <summary>Index 15. Whether flight status indicates special purpose indicator.</summary>
        public bool Spi;

        /// <summary>Index 16. Origin of this state's position.</summary>
        public PositionSource PositionSource;

        /// <summary>Index 17. Aircraft category. Only populated when the request used extended=1.</summary>
        public AircraftCategory Category;

        /// <summary>The top-level response's "time" field: state vectors are valid for [time-1, time].</summary>
        public DateTimeOffset? ResponseTime;

        /// <summary>Whether/how the OpenSky call for this plane has been made.</summary>
        public ApiCallState CallState = ApiCallState.NotCalled;
    }
}