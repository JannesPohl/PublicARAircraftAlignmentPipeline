using System;
using System.Collections.Generic;

namespace PlaneTracker
{
    /// <summary>
    /// Bounded history of a plane's readings converted into local Unity
    /// space. Rebuilt in full each conversion (not appended) so entries
    /// never go stale against an old origin.
    /// </summary>
    [Serializable]
    public class LocalPositionHistory
    {
        private readonly List<LocalPositionReading> _readings = new List<LocalPositionReading>();

        /// <summary>All retained readings, oldest first.</summary>
        public IReadOnlyList<LocalPositionReading> Readings => _readings;

        /// <summary>The most recent reading, or null if none exist yet.</summary>
        public LocalPositionReading? Latest => _readings.Count > 0 ? _readings[_readings.Count - 1] : (LocalPositionReading?)null;

        /// <summary>Replaces the entire history with freshly-converted readings.</summary>
        internal void ReplaceAll(IEnumerable<LocalPositionReading> freshReadings)
        {
            _readings.Clear();
            _readings.AddRange(freshReadings);
        }
    }
}