using System;
using UnityEngine;

namespace PlaneTracker
{
    /// <summary>A PositionReading converted into local Unity meters relative to an origin.</summary>
    [Serializable]
    public readonly struct LocalPositionReading
    {
        /// <summary>Position in local Unity meters (X=east, Y=up, Z=north).</summary>
        public readonly Vector3 Position;

        /// <summary>The source reading's original OpenSky timestamp.</summary>
        public readonly DateTimeOffset Timestamp;

        public LocalPositionReading(Vector3 position, DateTimeOffset timestamp)
        {
            Position = position;
            Timestamp = timestamp;
        }
    }
}