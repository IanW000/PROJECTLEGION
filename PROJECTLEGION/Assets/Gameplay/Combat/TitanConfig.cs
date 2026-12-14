using UnityEngine;
using Unity.Entities;

namespace ProjectLegion.Gameplay
{
    public sealed class TitanConfig : DroneCombatConfig
    {
        [Header("Walker / metres and seconds")]
        [SerializeField,Range(1.1f,1.5f)] private float radius;
        [SerializeField,Range(1,4)] private float speed;
        [SerializeField,Range(30,180)] private float turnDegrees;
        [SerializeField,Range(1,8)] private float acceleration;
        [Header("Cannon / rank interval is cooldown after discharge")]
        [SerializeField,Range(.4f,4)] private float chargeSeconds;
        [SerializeField,Range(.5f,2)] private float glow;

        internal TitanStats WalkerSnapshot() => new TitanStats
        {
            Ranks=Snapshot(), Radius=Mathf.Clamp(radius,1.1f,1.5f),
            Speed=Mathf.Clamp(speed,1,4), Turn=Mathf.Clamp(turnDegrees,30,180)*Mathf.Deg2Rad,
            Acceleration=Mathf.Clamp(acceleration,1,8), Charge=Mathf.Clamp(chargeSeconds,.4f,4),
            Glow=Mathf.Clamp(glow,.5f,2)
        };
    }

    internal struct TitanStats : IComponentData
    {
        internal DroneRanks Ranks;
        internal float Radius, Speed, Turn, Acceleration, Charge, Glow;
    }
}
