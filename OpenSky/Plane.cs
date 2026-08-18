using System;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>
    /// A single tracked aircraft, combining OpenSky (live position/telemetry,
    /// always populated) and AeroDataBox (supplementary flight/schedule
    /// info, may be unpopulated -- check AeroDataBox.CallState) data.
    /// A plain C# class, not a MonoBehaviour, since it's pure data. If a
    /// visual representation is needed, build a separate MonoBehaviour
    /// holding a reference to a Plane instance.
    /// </summary>
    [Serializable]
    public class Plane
    {
        /// <summary>ICAO 24-bit transponder address (lowercase hex). Primary identifier correlating OpenSky and AeroDataBox data.</summary>
        public string Icao24 { get; private set; }

        /// <summary>Data from OpenSky's "All State Vectors" endpoint.</summary>
        public OpenSkyData OpenSky { get; private set; } = new OpenSkyData();

        /// <summary>Data from AeroDataBox's "Flight Status" endpoint (may be unpopulated -- see CallState).</summary>
        public AeroDataBoxData AeroDataBox { get; private set; } = new AeroDataBoxData();

        /// <summary>Bounded history of recent position readings, most recent last. Updated whenever OpenSky data refreshes; used to derive heading/velocity from real fixes.</summary>
        public PositionHistory PositionHistory { get; private set; } = new PositionHistory();

        /// <summary>PositionHistory converted into local Unity space, kept in sync with LocalOrigin by LocalPositionConverter. Rebuilt in full each pass.</summary>
        public LocalPositionHistory LocalHistory { get; private set; } = new LocalPositionHistory();

        /// <summary>Computed local-space position/velocity. Null until LocalPositionConverter has processed this plane at least once.</summary>
        public PlaneLocalState LocalState { get; set; }

        /// <summary>
        /// This plane's PREDICTED current local-space position -- extrapolated
        /// forward from LocalState using elapsed time, not the static
        /// LocalState.Position snapshot (which goes stale between OpenSky
        /// updates). USE THIS wherever a plane's current apparent location
        /// matters (alignment yaw-correction targets, etc.) -- using the raw
        /// snapshot instead caused a confirmed overshoot-correct cycle when
        /// tracking a moving plane. Returns Vector3.zero if LocalState is unset.
        /// </summary>
        public Vector3 GetPredictedPosition()
        {
            if (LocalState == null)
                return Vector3.zero;

            if (LocalState.HeadingSource == HeadingSource.Unavailable)
                return LocalState.Position;

            float elapsedSeconds = (float)(DateTimeOffset.UtcNow - LocalState.ComputedAt).TotalSeconds;
            elapsedSeconds = Mathf.Max(elapsedSeconds, 0f); // guard against clock skew

            return LocalState.PredictPosition(elapsedSeconds);
        }

        /// <summary>Constructs a Plane from OpenSky data. AeroDataBox starts as an empty stub (CallState = NotCalled).</summary>
        public Plane(OpenSkyData openSkyData)
        {
            if (openSkyData == null)
                throw new ArgumentNullException(nameof(openSkyData));

            OpenSky = openSkyData;
            Icao24 = openSkyData.Icao24;
            PositionHistory.TryAddFromOpenSky(openSkyData);
        }

        /// <summary>Replaces OpenSky data with a fresher reading and appends it to PositionHistory. Icao24 must match.</summary>
        public void UpdateFromOpenSky(OpenSkyData openSkyData)
        {
            if (openSkyData == null)
                throw new ArgumentNullException(nameof(openSkyData));

            if (!string.Equals(openSkyData.Icao24, Icao24, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException(
                    $"icao24 mismatch: plane is '{Icao24}', update data is '{openSkyData.Icao24}'.");

            OpenSky = openSkyData;
            PositionHistory.TryAddFromOpenSky(openSkyData);
        }

        /// <summary>Replaces AeroDataBox data wholesale. No icao24 cross-check (AeroDataBox's response doesn't always echo the search key) -- caller is trusted to target the right Plane.</summary>
        public void UpdateFromAeroDataBox(AeroDataBoxData aeroDataBoxData)
        {
            if (aeroDataBoxData == null)
                throw new ArgumentNullException(nameof(aeroDataBoxData));

            AeroDataBox = aeroDataBoxData;
        }
    }
}