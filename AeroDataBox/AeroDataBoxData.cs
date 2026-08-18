using System;

namespace PlaneTracker
{
    /// <summary>A distance in multiple units at once, as AeroDataBox returns it: { meter, km, mile, nm, feet }.</summary>
    [Serializable]
    public struct AeroDataBoxDistance
    {
        public float Meter;
        public float Km;
        public float Mile;
        public float Nm;
        public float Feet;
    }

    /// <summary>
    /// Data from AeroDataBox's "Flight Status" endpoint for a single flight.
    /// AeroDataBox may return several flights per search; we keep only the
    /// single best match (typically the currently-airborne one).
    ///
    /// SCOPE: models only greatCircleDistance, departure/arrival,
    /// lastUpdatedUtc, number, callSign, status, isCargo, aircraft -- not
    /// aircraft.image, flightPlan, location, or airline. Keep
    /// withAircraftImage/withFlightPlan/withLocation false when calling.
    ///
    /// Every field is a stub that may remain unset -- check CallState first.
    /// </summary>
    [Serializable]
    public class AeroDataBoxData
    {
        /// <summary>Whether/how the API has been called for this plane (NoDataFound is a valid outcome).</summary>
        public ApiCallState CallState = ApiCallState.NotCalled;

        /// <summary>Criterion used to search for this flight (number, reg, callsign, icao24).</summary>
        public FlightSearchBy? SearchedBy;

        /// <summary>The raw search value sent to AeroDataBox (e.g. the icao24 or callsign used).</summary>
        public string SearchParam;

        /// <summary>When this data was fetched/last refreshed locally (distinct from the API's own LastUpdatedUtc field below).</summary>
        public DateTimeOffset? LastFetchedUtc;

        // ---- Core flight identity ----

        /// <summary>When AeroDataBox itself last updated this flight's data.</summary>
        public DateTimeOffset? LastUpdatedUtc;

        /// <summary>IATA/ICAO flight number, e.g. "AS 2223" (AeroDataBox includes a space between carrier code and number).</summary>
        public string Number;

        /// <summary>ATC callsign under which the flight operates, e.g. "QXE2223".</summary>
        public string CallSign;

        /// <summary>Current status of the flight (scheduled, en route, landed, etc.) -- see FlightStatus for the confirmed authoritative value set.</summary>
        public FlightStatus Status;

        /// <summary>Whether this is a cargo flight.</summary>
        public bool? IsCargo;

        /// <summary>Great-circle distance between departure and arrival airports, in multiple units simultaneously. Null if not present in the response.</summary>
        public AeroDataBoxDistance? GreatCircleDistance;

        // ---- Related sub-objects ----

        /// <summary>Aircraft details for the flight.</summary>
        public AeroDataBoxAircraft Aircraft = new AeroDataBoxAircraft();

        /// <summary>Departure airport and timing data.</summary>
        public AeroDataBoxMovement Departure = new AeroDataBoxMovement();

        /// <summary>Arrival airport and timing data.</summary>
        public AeroDataBoxMovement Arrival = new AeroDataBoxMovement();
    }

    /// <summary>Aircraft sub-object: reg/modeS/model. AeroDataBox's "image" sub-object is deliberately not modeled.</summary>
    [Serializable]
    public class AeroDataBoxAircraft
    {
        /// <summary>Aircraft registration, e.g. "N632QX".</summary>
        public string Reg;

        /// <summary>ICAO 24-bit Mode-S address in hex, e.g. "A8469E".</summary>
        public string ModeS;

        /// <summary>Aircraft model, e.g. "Embraer 175" -- a single combined string, not a separate ICAO type code.</summary>
        public string Model;
    }

    /// <summary>Airport sub-object of a Departure/Arrival movement: icao/iata/localCode/name/shortName/municipalityName/location/countryCode/timeZone.</summary>
    [Serializable]
    public class AeroDataBoxAirport
    {
        /// <summary>ICAO code, e.g. "KSEA". May be absent (one sample returned {"name":"Unknown"}).</summary>
        public string Icao;

        /// <summary>IATA code of the airport, e.g. "SEA".</summary>
        public string Iata;

        /// <summary>Local/national airport code, if different from IATA/ICAO.</summary>
        public string LocalCode;

        /// <summary>Airport name, e.g. "Seattle Tacoma".</summary>
        public string Name;

        /// <summary>Shorter airport name, e.g. "Tacoma".</summary>
        public string ShortName;

        /// <summary>The municipality/city the airport serves, e.g. "Seattle".</summary>
        public string MunicipalityName;

        /// <summary>Airport latitude, decimal degrees.</summary>
        public float? Latitude;

        /// <summary>Airport longitude, decimal degrees.</summary>
        public float? Longitude;

        /// <summary>ISO country code, e.g. "US".</summary>
        public string CountryCode;

        /// <summary>IANA time zone name, e.g. "America/Los_Angeles".</summary>
        public string TimeZone;
    }

    /// <summary>
    /// Shared shape for Departure/Arrival ("Movement" in AeroDataBox terms):
    /// airport, scheduledTime, revisedTime, predictedTime (a real field
    /// distinct from revisedTime), runwayTime, terminal, checkInDesk, gate,
    /// baggageBelt, runway, quality.
    /// </summary>
    [Serializable]
    public class AeroDataBoxMovement
    {
        /// <summary>The airport for this movement.</summary>
        public AeroDataBoxAirport Airport = new AeroDataBoxAirport();

        /// <summary>Scheduled time (local to the airport).</summary>
        public DateTimeOffset? ScheduledTimeLocal;

        /// <summary>Scheduled time (UTC).</summary>
        public DateTimeOffset? ScheduledTimeUtc;

        /// <summary>Revised time (local) -- AeroDataBox's updated estimate, distinct from PredictedTime.</summary>
        public DateTimeOffset? RevisedTimeLocal;

        /// <summary>Revised time (UTC).</summary>
        public DateTimeOffset? RevisedTimeUtc;

        /// <summary>Predicted time (local) -- a real field, separate from RevisedTime.</summary>
        public DateTimeOffset? PredictedTimeLocal;

        /// <summary>Predicted time (UTC).</summary>
        public DateTimeOffset? PredictedTimeUtc;

        /// <summary>Actual (runway) time (local), once known.</summary>
        public DateTimeOffset? RunwayTimeLocal;

        /// <summary>Actual (runway) time (UTC), once known.</summary>
        public DateTimeOffset? RunwayTimeUtc;

        /// <summary>Terminal, if known.</summary>
        public string Terminal;

        /// <summary>Check-in desk(s), departures only, if known.</summary>
        public string CheckInDesk;

        /// <summary>Gate, if known.</summary>
        public string Gate;

        /// <summary>Baggage belt (arrivals only), if known.</summary>
        public string BaggageBelt;

        /// <summary>Runway used, if known (subject to airport coverage).</summary>
        public string Runway;

        /// <summary>Data quality flags for this movement (Basic/Live/Approximate). Check before trusting predicted/revised/runway times.</summary>
        public DataQuality Quality;

        /// <summary>
        /// The most trustworthy time available, in priority order:
        /// RunwayTime > RevisedTime > PredictedTime > ScheduledTime. Null if
        /// none are populated. Centralized here so PlaneDebugDisplay and
        /// AeroDataBoxScheduler use the same priority logic.
        /// </summary>
        public DateTimeOffset? GetBestAvailableTime()
        {
            return RunwayTimeUtc
                ?? RevisedTimeUtc
                ?? PredictedTimeUtc
                ?? ScheduledTimeUtc;
        }
    }
}