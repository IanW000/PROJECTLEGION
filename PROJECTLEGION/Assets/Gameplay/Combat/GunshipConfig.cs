using Unity.Entities;
using UnityEngine;

namespace ProjectLegion.Gameplay
{
    public sealed class GunshipConfig : DroneCombatConfig
    {
        [Header("Flight / metres and seconds")]
        [SerializeField,Range(1,16)] private float speed;
        [SerializeField,Range(2,32)] private float acceleration;
        [SerializeField,Range(2,10)] private float clearance;
        [SerializeField,Range(45,540)] private float turnRate;
        [SerializeField,Range(.04f,.5f)] private float arrivalTolerance;
        [SerializeField,Range(1,12)] private float verticalSpeed;
        [SerializeField,Range(1,4)] private float obstacleMargin;
        [SerializeField,Range(8,30)] private float altitudeLimit;
        [Header("Three-round burst / damage per round, interval between bursts")]
        [SerializeField,Range(.07f,.2f)] private float roundSpacing;

        internal AirStats FlightSnapshot() => new AirStats
        {
            Ranks = Snapshot(), Speed = Mathf.Clamp(speed,1,16),
            Acceleration = Mathf.Clamp(acceleration,2,32), Clearance = Mathf.Clamp(clearance,2,10),
            Turn = Mathf.Clamp(turnRate,45,540)*Mathf.Deg2Rad,
            Tolerance = Mathf.Clamp(arrivalTolerance,.04f,.5f), Climb = Mathf.Clamp(verticalSpeed,1,12),
            Margin = Mathf.Clamp(obstacleMargin,1,4), Ceiling = Mathf.Clamp(altitudeLimit,8,30),
            RoundSpacing = Mathf.Clamp(roundSpacing,.07f,.2f)
        };
    }

    internal struct AirStats : IComponentData
    {
        internal DroneRanks Ranks;
        internal float Speed, Acceleration, Clearance, Turn, Tolerance, Climb, Margin, Ceiling, RoundSpacing;
    }
}
