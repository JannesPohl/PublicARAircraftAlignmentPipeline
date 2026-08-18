using UnityEngine;

namespace PlaneTracker
{
    /// <summary>
    /// Shared logic for deciding whether a plane is "relevant" (worth
    /// displaying/converting). minVelocityForSmallOrLightMps used to be
    /// duplicated across 4 scripts and could drift out of sync; now a
    /// single shared value (PlaneFilterSettings). Explicit-parameter
    /// overloads remain for callers wanting their own value; new call
    /// sites should prefer the shared-threshold overloads.
    /// </summary>
    public static class PlaneFilter
    {
        /// <summary>
        /// True for likely airliners, cargo, or other large/fast aircraft.
        /// OpenSky's AircraftCategory is a weight class, not aircraft type
        /// (a Citation and a Cessna 172 can both report Light/Small):
        ///   - Large/HighVortexLarge/Heavy/HighPerformance always included.
        ///   - Small/Light included only if speed exceeds minVelocityForSmallOrLightMps (catches fast business jets, excludes GA/gliders/balloons).
        ///   - Everything else excluded.
        /// </summary>
        /// <param name="category">The aircraft's OpenSky category.</param>
        /// <param name="velocityMps">The aircraft's ground speed in m/s, if known.</param>
        /// <param name="minVelocityForSmallOrLightMps">Minimum speed for a Small/Light aircraft to still be considered relevant.</param>
        public static bool IsRelevantAircraft(
            AircraftCategory category, float? velocityMps, float minVelocityForSmallOrLightMps)
        {
            switch (category)
            {
                case AircraftCategory.Large:
                case AircraftCategory.HighVortexLarge:
                case AircraftCategory.Heavy:
                case AircraftCategory.HighPerformance:
                    return true;

                case AircraftCategory.Small:
                case AircraftCategory.Light:
                case AircraftCategory.NoInformation:
                case AircraftCategory.NoAdsbEmitterCategoryInfo:
                    // no velocity -> can't confirm it's fast, exclude
                    return velocityMps.HasValue && velocityMps.Value >= minVelocityForSmallOrLightMps;

                default:
                    return false;
            }
        }

        /// <summary>Convenience overload operating directly on a Plane's latest OpenSky data.</summary>
        public static bool IsRelevantAircraft(Plane plane, float minVelocityForSmallOrLightMps)
        {
            if (plane?.OpenSky == null)
                return false;

            return IsRelevantAircraft(plane.OpenSky.Category, plane.OpenSky.Velocity, minVelocityForSmallOrLightMps);
        }

        /// <summary>Uses the centralized shared threshold (PlaneFilterSettings) instead of requiring a caller-supplied one. Prefer for new call sites.</summary>
        public static bool IsRelevantAircraft(AircraftCategory category, float? velocityMps)
        {
            return IsRelevantAircraft(category, velocityMps, PlaneFilterSettings.MinVelocityForSmallOrLightMps);
        }

        /// <summary>Operates on a Plane directly and uses the centralized shared threshold.</summary>
        public static bool IsRelevantAircraft(Plane plane)
        {
            if (plane?.OpenSky == null)
                return false;

            return IsRelevantAircraft(plane.OpenSky.Category, plane.OpenSky.Velocity, PlaneFilterSettings.MinVelocityForSmallOrLightMps);
        }
    }

    /// <summary>
    /// Holds the single, centralized, Inspector-settable
    /// MinVelocityForSmallOrLightMps threshold used by PlaneFilter's
    /// shared-threshold overloads. A MonoBehaviour so it's settable from
    /// one place in the scene (e.g. alongside PlaneManager).
    /// </summary>
    public class PlaneFilterSettings : MonoBehaviour
    {
        [Tooltip("Minimum ground speed (m/s) for a 'Small'/'Light' aircraft to count as relevant (e.g. a fast business jet, not GA/gliders/balloons). Centralized here so every script agrees.")]
        [SerializeField] private float minVelocityForSmallOrLightMps = 130f;

        /// <summary>The current shared threshold. Defaults to 130 if no PlaneFilterSettings exists in the scene.</summary>
        public static float MinVelocityForSmallOrLightMps { get; private set; } = 130f;

        private void Awake()
        {
            MinVelocityForSmallOrLightMps = minVelocityForSmallOrLightMps;
        }

        private void OnValidate()
        {
            // keeps the static value live-updated while tuning in the Inspector during Play Mode
            MinVelocityForSmallOrLightMps = minVelocityForSmallOrLightMps;
        }
    }
}